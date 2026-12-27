using System.Collections.Concurrent;
using RateGuard.Core;
using RateGuard.LocalServer;
using Xunit.Abstractions;

namespace RateGuard.Tests;

/// <summary>The project's guarantee, tested with several limiters attacking one key on a real server.</summary>
[Collection(RedisFixture.Collection)]
public class SharedQuotaTests(RedisFixture redis, ITestOutputHelper output)
{
    private const int Instances = 4;

    /// <summary>One token an hour: nothing refills during a test, so the right answer is an exact number.</summary>
    private static readonly BucketLimit HundredOnly = new(100, 1, TimeSpan.FromHours(1));

    [Fact]
    public async Task Instances_racing_for_one_key_allow_exactly_the_capacity()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, Instances);
        for (var round = 0; round < 5; round++)
        {
            var key = Fleet.NewKey();
            var decisions = await AttackAsync(2_000, i => fleet.Limiters[i % Instances].SpendAsync(key, HundredOnly).AsTask());

            Assert.Equal(100, decisions.Count(d => d.Allowed));
            // Each token was handed out once: the bucket counted down 99, 98, ... 0 without a repeat.
            Assert.Equal(Enumerable.Range(0, 100), decisions.Where(d => d.Allowed).Select(d => d.Remaining).Order());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(300)] // A slow machine: one request arrives, then nothing for a while.
    public async Task Under_sustained_load_no_window_exceeds_capacity_plus_refill(int startupPauseMs)
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, Instances);
        var limit = new BucketLimit(capacity: 20, refill: 50, period: TimeSpan.FromSeconds(1));
        var key = Fleet.NewKey();
        var decisions = new ConcurrentBag<RateDecision>();
        decisions.Add(await fleet.Limiters[0].SpendAsync(key, limit));
        await Task.Delay(startupPauseMs);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Task.WhenAll(Enumerable.Range(0, Instances * 4).Select(worker => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                decisions.Add(await fleet.Limiters[worker % Instances].SpendAsync(key, limit));
            }
        })));

        var allowed = decisions.Where(d => d.Allowed).Select(d => (d.ClockMicros, 1)).ToList();
        Assert.True(Quota.WorstExcess(limit, allowed) <= 0);

        // And it is not merely strict. Replayed in the order Redis saw them, one bucket makes the same decisions, so the
        // servers together behave as one. This holds however unevenly the requests arrive, for example on a busy machine.
        var inOrder = decisions.OrderBy(d => d.ClockMicros).ToList();
        BucketState? state = null;
        var expected = 0;
        foreach (var decision in inOrder)
        {
            (state, var replayed) = TokenBucket.Spend(limit, state, decision.ClockMicros, 1);
            expected += replayed.Allowed ? 1 : 0;
        }

        var span = inOrder[^1].ClockMicros - inOrder[0].ClockMicros;
        var pause = inOrder.Zip(inOrder.Skip(1), (first, second) => second.ClockMicros - first.ClockMicros).Max();
        output.WriteLine(
            $"{decisions.Count} requests in {span / 1e6:F2} s, longest pause {pause / 1e3:F0} ms: "
            + $"{allowed.Count} allowed, one bucket would allow {expected}");
        Assert.Equal(expected, allowed.Count);
    }

    [Fact]
    public async Task Mixed_costs_racing_for_one_key_never_spend_more_than_the_capacity()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, Instances);
        var key = Fleet.NewKey();

        var spent = await AttackAsync(1_000, async i =>
        {
            var cost = 1 + i % 7;
            return (await fleet.Limiters[i % Instances].SpendAsync(key, HundredOnly, cost)).Allowed ? cost : 0;
        });

        Assert.Equal(100, spent.Sum());
    }

    [Fact]
    public async Task The_naive_read_then_write_limiter_is_right_alone_but_breaks_the_limit_when_servers_race()
    {
        await using var fleet = await Fleet.ConnectAsync(redis.Endpoint, Instances);
        var naive = fleet.Databases.ConvertAll(db => new NaiveRedisLimiter(db));

        // One request at a time it is a correct limiter, so what follows is the race and not some other bug.
        var key = Fleet.NewKey();
        var alone = 0;
        for (var i = 0; i < 150; i++)
        {
            alone += (await naive[i % Instances].SpendAsync(key, HundredOnly)).Allowed ? 1 : 0;
        }

        Assert.Equal(100, alone);

        // Now each server sends its next request only after the previous answer: just four requests in flight.
        var raceKey = Fleet.NewKey();
        var perServer = await Task.WhenAll(naive.Select(limiter => Task.Run(async () =>
        {
            var allowed = 0;
            for (var i = 0; i < 500; i++)
            {
                allowed += (await limiter.SpendAsync(raceKey, HundredOnly)).Allowed ? 1 : 0;
            }

            return allowed;
        })));

        await fleet.Databases[0].KeyDeleteAsync([key, raceKey]);
        output.WriteLine($"Naive limiter allowed {perServer.Sum()} requests on a quota of 100, with 4 in flight");
        Assert.True(perServer.Sum() > 100, $"Expected the race to show; allowed {perServer.Sum()}.");
    }

    [Fact]
    public async Task The_guarantee_comes_from_the_script_running_as_one_step()
    {
        // The same limiter and the same script, on a server told not to run scripts atomically.
        using var server = new LocalRedis(atomicScripts: false);
        await using var fleet = await Fleet.ConnectAsync(server.Endpoint, Instances);
        var worst = 0;
        for (var round = 0; round < 10 && worst <= 100; round++)
        {
            var key = Fleet.NewKey();
            var decisions = await AttackAsync(2_000, i => fleet.Limiters[i % Instances].SpendAsync(key, HundredOnly).AsTask());
            worst = Math.Max(worst, decisions.Count(d => d.Allowed));
        }

        output.WriteLine($"Without atomic scripts: {worst} allowed on a quota of 100");
        Assert.True(worst > 100, $"Expected the race to show; allowed {worst}.");
    }

    private static async Task<T[]> AttackAsync<T>(int requests, Func<int, Task<T>> send)
    {
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, requests).Select(i => Task.Run(async () =>
        {
            await go.Task;
            return await send(i);
        })).ToArray();
        go.SetResult();
        return await Task.WhenAll(tasks);
    }
}
