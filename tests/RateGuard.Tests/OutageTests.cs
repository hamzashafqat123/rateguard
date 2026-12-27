using Microsoft.Extensions.Logging.Abstractions;
using RateGuard.AspNetCore;
using RateGuard.Core;
using RateGuard.LocalServer;
using RateGuard.Redis;
using StackExchange.Redis;

namespace RateGuard.Tests;

public class CircuitBreakerTests
{
    private readonly ManualClock _clock = new();
    private readonly CircuitBreaker _breaker;

    public CircuitBreakerTests() => _breaker = new CircuitBreaker(3, TimeSpan.FromSeconds(5), _clock);

    [Fact]
    public void Opens_only_after_failures_in_a_row()
    {
        Call(false);
        Call(false);
        Call(true);
        Call(false);
        Call(false);
        Assert.Equal(BreakerState.Closed, _breaker.State);

        Call(false);

        Assert.Equal(BreakerState.Open, _breaker.State);
        Assert.False(_breaker.TryEnter(out _));
        Assert.Equal(TimeSpan.FromSeconds(5), _breaker.TimeToTrial);
    }

    [Fact]
    public async Task After_the_break_exactly_one_of_many_callers_gets_the_trial()
    {
        Open();
        _clock.Advance(TimeSpan.FromSeconds(5));

        var entered = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => _breaker.TryEnter(out var _))));

        Assert.Single(entered, e => e);
        Assert.Equal(BreakerState.HalfOpen, _breaker.State);
    }

    [Theory]
    [InlineData(true, BreakerState.Closed)]
    [InlineData(false, BreakerState.Open)]
    public void The_trial_decides_what_happens_next(bool succeeds, BreakerState expected)
    {
        Open();
        _clock.Advance(TimeSpan.FromSeconds(5));

        Call(succeeds);

        Assert.Equal(expected, _breaker.State);
    }

    [Fact]
    public void A_slow_call_from_before_the_outage_changes_nothing()
    {
        Assert.True(_breaker.TryEnter(out var old));
        Open();

        Assert.False(_breaker.Report(old, succeeded: true));

        Assert.Equal(BreakerState.Open, _breaker.State);
    }

    private void Open()
    {
        Call(false);
        Call(false);
        Call(false);
    }

    private void Call(bool succeeds)
    {
        Assert.True(_breaker.TryEnter(out var ticket));
        _breaker.Report(ticket, succeeds);
    }
}

public class LocalRateLimiterTests
{
    private static readonly BucketLimit OnePerSecond = new(2, 1, TimeSpan.FromSeconds(1));

    [Fact]
    public async Task Parallel_callers_in_one_process_cannot_overspend()
    {
        var limiter = new LocalRateLimiter(TimeProvider.System);
        var limit = new BucketLimit(100, 1, TimeSpan.FromHours(1));

        var decisions = await Task.WhenAll(
            Enumerable.Range(0, 2_000).Select(_ => Task.Run(async () => await limiter.SpendAsync("k", limit))));

        Assert.Equal(100, decisions.Count(d => d.Allowed));
    }

    [Fact]
    public async Task Refilled_buckets_are_forgotten()
    {
        var clock = new ManualClock();
        var limiter = new LocalRateLimiter(clock);
        await limiter.SpendAsync("a", OnePerSecond);
        await limiter.SpendAsync("b", OnePerSecond, 2);
        clock.Advance(TimeSpan.FromSeconds(1.5));

        await limiter.SpendAsync("c", OnePerSecond);

        Assert.Equal(2, limiter.BucketCount); // "a" is full again and gone; "b" and "c" remain.
    }

    [Fact]
    public async Task Memory_is_capped_and_the_overflow_is_still_limited()
    {
        var limiter = new LocalRateLimiter(new ManualClock(), maxBuckets: 10);
        var allowed = 0;
        for (var i = 0; i < 100; i++)
        {
            allowed += (await limiter.SpendAsync($"client-{i}", OnePerSecond)).Allowed ? 1 : 0;
        }

        Assert.Equal(11, limiter.BucketCount);
        Assert.Equal(12, allowed); // Ten clients with their own bucket, then two tokens for everyone else.
    }
}

/// <summary>Stops and starts a real server under the limiter.</summary>
public class OutageTests
{
    private static readonly BucketLimit TenOnly = new(10, 1, TimeSpan.FromHours(1));

    [Fact]
    public async Task Each_failure_policy_does_what_it_says_and_the_store_is_used_again_after_recovery()
    {
        using var server = new LocalRedis();
        await using var connection = await ConnectAsync(server);
        var limiter = Guard(connection, instances: 2);
        Assert.Equal(DecisionSource.Shared, (await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Reject)).Source);

        server.Stop();
        var local = new List<RateDecision>();
        for (var i = 0; i < 20; i++)
        {
            local.Add(await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.LimitLocally));
        }

        var open = await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Allow);
        var closed = await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Reject);

        Assert.All(local, d => Assert.Equal(DecisionSource.Local, d.Source));
        Assert.Equal(5, local.Count(d => d.Allowed)); // Half of the quota, because two instances are expected.
        Assert.True(open.Allowed);
        Assert.False(closed.Allowed);
        Assert.Equal(DecisionSource.Unavailable, closed.Source);

        server.Start();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        RateDecision back;
        do
        {
            await Task.Delay(100);
            back = await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Reject);
        }
        while (back.Source != DecisionSource.Shared && DateTime.UtcNow < deadline);

        Assert.Equal(DecisionSource.Shared, back.Source);
        Assert.Equal(BreakerState.Closed, limiter.Breaker.State);
    }

    [Fact]
    public async Task During_an_outage_the_instances_together_stay_within_one_quota()
    {
        using var server = new LocalRedis();
        await using var one = await ConnectAsync(server);
        await using var two = await ConnectAsync(server);
        GuardedLimiter[] instances = [Guard(one, 2), Guard(two, 2)];
        server.Stop();

        var decisions = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => Task.Run(
            async () => await instances[i % 2].SpendAsync("k", TenOnly, 1, WhenStoreIsDown.LimitLocally))));

        Assert.Equal(10, decisions.Count(d => d.Allowed));
    }

    [Fact]
    public async Task An_open_breaker_stops_asking_the_store()
    {
        var store = new BrokenStore(new LimiterUnavailableException("down", new TimeoutException()));
        var limiter = Guard(store, new ManualClock());

        for (var i = 0; i < 50; i++)
        {
            await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Allow);
        }

        Assert.Equal(3, store.Calls);
    }

    [Fact]
    public async Task An_unexpected_exception_during_the_trial_does_not_jam_the_breaker()
    {
        var clock = new ManualClock();
        var store = new BrokenStore(new InvalidOperationException("bug"));
        var limiter = Guard(store, clock);
        for (var i = 0; i < 3; i++)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(Spend);
        }

        clock.Advance(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<InvalidOperationException>(Spend); // The trial.
        clock.Advance(TimeSpan.FromSeconds(5));

        await Assert.ThrowsAsync<InvalidOperationException>(Spend); // A new trial, so the first one was accounted for.
        Assert.Equal(5, store.Calls);

        async Task Spend() => await limiter.SpendAsync("k", TenOnly, 1, WhenStoreIsDown.Allow);
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(LocalRedis server)
    {
        var config = ConfigurationOptions.Parse(server.Endpoint);
        config.AbortOnConnectFail = false;
        config.BacklogPolicy = BacklogPolicy.FailFast;
        config.ReconnectRetryPolicy = new LinearRetry(200);
        return await ConnectionMultiplexer.ConnectAsync(config);
    }

    private static GuardedLimiter Guard(ConnectionMultiplexer connection, int instances) => new(
        new RedisRateLimiter(connection, new RedisRateLimiterOptions { Timeout = TimeSpan.FromSeconds(5) }),
        new LocalRateLimiter(TimeProvider.System),
        new CircuitBreaker(3, TimeSpan.FromMilliseconds(500), TimeProvider.System),
        instances,
        NullLogger<GuardedLimiter>.Instance);

    private static GuardedLimiter Guard(IRateLimiter store, TimeProvider clock) => new(
        store,
        new LocalRateLimiter(clock),
        new CircuitBreaker(3, TimeSpan.FromSeconds(5), clock),
        1,
        NullLogger<GuardedLimiter>.Instance);

    private sealed class BrokenStore(Exception error) : IRateLimiter
    {
        public int Calls { get; private set; }

        public ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost = 1)
        {
            Calls++;
            return ValueTask.FromException<RateDecision>(error);
        }
    }
}
