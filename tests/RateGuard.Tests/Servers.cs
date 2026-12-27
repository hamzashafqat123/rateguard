using RateGuard.LocalServer;
using RateGuard.Redis;
using StackExchange.Redis;

namespace RateGuard.Tests;

/// <summary>
/// One Redis-protocol server for the whole run: the real one named in RATEGUARD_TEST_REDIS (CI), or embedded Garnet.
/// </summary>
public sealed class RedisFixture : IDisposable
{
    public const string Collection = "redis";
    private readonly LocalRedis? _local;

    public RedisFixture()
    {
        var external = Environment.GetEnvironmentVariable("RATEGUARD_TEST_REDIS");
        _local = string.IsNullOrEmpty(external) ? new LocalRedis() : null;
        Endpoint = _local?.Endpoint ?? external!;
    }

    public string Endpoint { get; }

    public void Dispose() => _local?.Dispose();
}

[CollectionDefinition(RedisFixture.Collection)]
public sealed class RedisCollection : ICollectionFixture<RedisFixture>;

/// <summary>
/// Stands for the app servers: each has its own connection and its own limiter object, and they share nothing else.
/// </summary>
internal sealed class Fleet : IAsyncDisposable
{
    private readonly List<ConnectionMultiplexer> _connections;

    private Fleet(List<ConnectionMultiplexer> connections)
    {
        _connections = connections;
        // A slow test machine must not look like an outage.
        var options = new RedisRateLimiterOptions { Timeout = TimeSpan.FromSeconds(20) };
        Limiters = connections.ConvertAll(c => new RedisRateLimiter(c, options));
        Databases = connections.ConvertAll(c => c.GetDatabase());
    }

    public List<RedisRateLimiter> Limiters { get; }

    public List<IDatabase> Databases { get; }

    public static async Task<Fleet> ConnectAsync(string endpoint, int size)
    {
        var connections = new List<ConnectionMultiplexer>();
        for (var i = 0; i < size; i++)
        {
            connections.Add(await ConnectionMultiplexer.ConnectAsync($"{endpoint},syncTimeout=20000,asyncTimeout=20000"));
        }

        return new Fleet(connections);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }
    }

    public static string NewKey() => Guid.NewGuid().ToString("N");
}
