using RateGuard.Core;
using RateGuard.Redis;
using StackExchange.Redis;

namespace RateGuard.Tests;

[Collection(RedisFixture.Collection)]
public class RedisRateLimiterTests(RedisFixture redis)
{
    private static readonly BucketLimit HundredOnly = new(100, 1, TimeSpan.FromHours(1));

    [Fact]
    public async Task Script_and_CSharp_agree_on_every_decision()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var random = new Random(7);
        foreach (var limit in new BucketLimit[]
        {
            new(5, 40, TimeSpan.FromSeconds(1)), new(3, 7_919, TimeSpan.FromSeconds(60)), new(90_000, 104_729, TimeSpan.FromDays(1)),
        })
        {
            var key = Fleet.NewKey();
            BucketState? state = null;
            for (var i = 0; i < 150; i++)
            {
                var cost = random.Next(1, limit.Capacity + 1);
                var actual = await fleet.Limiters[0].SpendAsync(key, limit, cost);

                // Replay with the clock reading Redis used. Every field must match to the microsecond.
                (state, var expected) = TokenBucket.Spend(limit, state, actual.ClockMicros, cost);
                Assert.Equal(expected with { Source = DecisionSource.Shared }, actual);
                await Task.Delay(random.Next(0, 6));
            }
        }
    }

    [Fact]
    public async Task Key_outlives_the_refill_and_then_disappears()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var limit = new BucketLimit(10, 10, TimeSpan.FromSeconds(1));
        var key = Fleet.NewKey();

        var decision = await fleet.Limiters[0].SpendAsync(key, limit, 10);
        var ttl = await fleet.Databases[0].KeyTimeToLiveAsync(StoredKey(key, limit));

        Assert.Equal(TimeSpan.FromSeconds(1), decision.FullAfter);
        Assert.InRange(ttl!.Value, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(2));
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(await fleet.Databases[0].KeyExistsAsync(StoredKey(key, limit)));
    }

    [Fact]
    public async Task A_denied_request_writes_nothing()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var key = Fleet.NewKey();
        await fleet.Limiters[0].SpendAsync(key, HundredOnly, 100);
        var before = await fleet.Databases[0].HashGetAllAsync(StoredKey(key, HundredOnly));

        Assert.False((await fleet.Limiters[0].SpendAsync(key, HundredOnly)).Allowed);

        Assert.Equal(before, await fleet.Databases[0].HashGetAllAsync(StoredKey(key, HundredOnly)));
    }

    [Fact]
    public async Task A_flushed_script_cache_goes_unnoticed_and_spends_once()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 4);
        var key = Fleet.NewKey();
        await fleet.Limiters[0].SpendAsync(key, HundredOnly);
        await fleet.Databases[0].ExecuteAsync("SCRIPT", "FLUSH");

        var decisions = await Task.WhenAll(
            Enumerable.Range(0, 200).Select(i => fleet.Limiters[i % 4].SpendAsync(key, HundredOnly).AsTask()));

        Assert.Equal(99, decisions.Count(d => d.Allowed));
    }

    [Fact]
    public async Task When_the_server_clock_steps_back_the_bucket_does_not_refill()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var limit = new BucketLimit(5, 1_000, TimeSpan.FromSeconds(1));
        var key = Fleet.NewKey();
        var now = (await fleet.Limiters[0].SpendAsync(key, limit)).ClockMicros;
        // An empty bucket saved one minute in the future is what a one-minute step back looks like.
        await fleet.Databases[0].HashSetAsync(StoredKey(key, limit), [new("level", 0), new("at", now + 60_000_000)]);

        var decision = await fleet.Limiters[0].SpendAsync(key, limit);

        Assert.False(decision.Allowed);
        Assert.InRange(decision.RetryAfter, TimeSpan.FromSeconds(50), TimeSpan.FromSeconds(61));
    }

    [Fact]
    public async Task Clients_and_periods_do_not_share_buckets()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var key = Fleet.NewKey();
        await fleet.Limiters[0].SpendAsync(key, HundredOnly, 100);

        Assert.True((await fleet.Limiters[0].SpendAsync(Fleet.NewKey(), HundredOnly)).Allowed);
        Assert.True((await fleet.Limiters[0].SpendAsync(key, new BucketLimit(100, 1, TimeSpan.FromHours(2)))).Allowed);
    }

    [Fact]
    public async Task Changing_the_capacity_keeps_what_was_already_spent()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var key = Fleet.NewKey();
        await fleet.Limiters[0].SpendAsync(key, HundredOnly, 95);

        var raised = await fleet.Limiters[0].SpendAsync(key, new BucketLimit(200, 1, TimeSpan.FromHours(1)));
        var lowered = await fleet.Limiters[0].SpendAsync(key, new BucketLimit(2, 1, TimeSpan.FromHours(1)));

        Assert.Equal(4, raised.Remaining);
        Assert.Equal(1, lowered.Remaining);
    }

    [Fact]
    public async Task A_cost_above_the_capacity_is_an_error_not_an_endless_denial()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            async () => await fleet.Limiters[0].SpendAsync(Fleet.NewKey(), HundredOnly, 101));
    }

    [Fact]
    public async Task An_error_from_the_server_is_reported_as_unavailable()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, 1);
        var key = Fleet.NewKey();
        await fleet.Databases[0].ListLeftPushAsync(StoredKey(key, HundredOnly), "not a bucket");

        await Assert.ThrowsAsync<LimiterUnavailableException>(async () => await fleet.Limiters[0].SpendAsync(key, HundredOnly));
        await fleet.Databases[0].KeyDeleteAsync(StoredKey(key, HundredOnly));
    }

    [Fact]
    public async Task A_server_that_accepts_connections_but_never_answers_times_out()
    {
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        await using var connection = await ConnectionMultiplexer.ConnectAsync(
            $"{silent.LocalEndpoint},abortConnect=false,connectTimeout=300,connectRetry=1");
        var limiter = new RedisRateLimiter(connection, new RedisRateLimiterOptions { Timeout = TimeSpan.FromMilliseconds(200) });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await Assert.ThrowsAsync<LimiterUnavailableException>(async () => await limiter.SpendAsync("k", HundredOnly));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3));
    }

    private static string StoredKey(string key, BucketLimit limit) => $"rateguard:{key}:{limit.Period.TotalSeconds}s";
}
