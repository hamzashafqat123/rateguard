using System.Security.Cryptography;
using System.Text;
using RateGuard.Core;
using StackExchange.Redis;

namespace RateGuard.Redis;

public sealed class RedisRateLimiterOptions
{
    public string KeyPrefix { get; init; } = "rateguard:";

    /// <summary>How long a request may wait for Redis before the store counts as unavailable.</summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// Shares buckets between processes through one Lua script (<c>spend.lua</c>).
/// Needs Redis 5 or later: the script reads the clock and then writes.
/// </summary>
public sealed class RedisRateLimiter(IConnectionMultiplexer redis, RedisRateLimiterOptions? options = null) : IRateLimiter
{
    private static readonly string Script = ReadScript();
    private static readonly byte[] ScriptHash = SHA1.HashData(Encoding.UTF8.GetBytes(Script));

    private readonly RedisRateLimiterOptions _options = options ?? new RedisRateLimiterOptions();

    public async ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var price = limit.PriceOf(cost);

        // The period sets the size of a unit, so a changed period must not reuse old numbers.
        RedisKey redisKey = $"{_options.KeyPrefix}{key}:{(long)limit.Period.TotalSeconds}s";
        RedisValue[] args = [limit.FullLevel, limit.Refill, price];

        try
        {
            var reply = await RunAsync(redis.GetDatabase(), redisKey, args).WaitAsync(_options.Timeout);
            var values = (long[])reply!;
            return TokenBucket.Describe(
                limit, new BucketState(values[1], values[2]), values[3], cost, values[0] == 1, DecisionSource.Shared);
        }
        catch (Exception e) when (e is RedisException or TimeoutException or ObjectDisposedException)
        {
            throw new LimiterUnavailableException("Redis did not answer the rate-limit check.", e);
        }
    }

    private static async Task<RedisResult> RunAsync(IDatabase db, RedisKey key, RedisValue[] args)
    {
        try
        {
            return await db.ScriptEvaluateAsync(ScriptHash, [key], args);
        }
        catch (RedisServerException e) when (e.Message.StartsWith("NOSCRIPT", StringComparison.Ordinal))
        {
            // Redis restarted or its script cache was flushed. NOSCRIPT proves nothing ran, so sending again cannot
            // spend twice. No other error is retried. EVAL runs the script and caches it in the same round trip.
            return await db.ExecuteAsync("EVAL", [Script, 1, key, .. args.Select(a => (object)a)]);
        }
    }

    private static string ReadScript()
    {
        using var stream = typeof(RedisRateLimiter).Assembly.GetManifestResourceStream("spend.lua")!;
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
