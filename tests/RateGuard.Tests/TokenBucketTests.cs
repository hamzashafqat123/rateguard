using RateGuard.Core;

namespace RateGuard.Tests;

public class TokenBucketTests
{
    private static readonly BucketLimit TenPerSecond = new(capacity: 5, refill: 10, period: TimeSpan.FromSeconds(1));

    [Fact]
    public void A_new_client_starts_with_a_full_bucket()
    {
        var (state, decision) = TokenBucket.Spend(TenPerSecond, null, nowMicros: 1_000, cost: 1);

        Assert.True(decision.Allowed);
        Assert.Equal(4, decision.Remaining);
        Assert.Equal(new BucketState(4_000_000, 1_000), state);
    }

    [Fact]
    public void An_empty_bucket_denies_until_exactly_the_promised_moment()
    {
        var (empty, _) = TokenBucket.Spend(TenPerSecond, null, 0, cost: 5);
        var (_, denied) = TokenBucket.Spend(TenPerSecond, empty, 0, cost: 1);
        var wait = denied.RetryAfter.Ticks / TimeSpan.TicksPerMicrosecond;

        Assert.False(denied.Allowed);
        Assert.Equal(100_000, wait);
        Assert.False(TokenBucket.Spend(TenPerSecond, empty, wait - 1, 1).Decision.Allowed);
        Assert.True(TokenBucket.Spend(TenPerSecond, empty, wait, 1).Decision.Allowed);
    }

    [Fact]
    public void Refill_stops_at_capacity_however_long_the_client_was_idle()
    {
        var (empty, _) = TokenBucket.Spend(TenPerSecond, null, 0, cost: 5);

        var (_, decision) = TokenBucket.Spend(TenPerSecond, empty, long.MaxValue, cost: 1);

        Assert.Equal(4, decision.Remaining);
    }

    [Fact]
    public void A_denied_request_costs_nothing()
    {
        var (low, _) = TokenBucket.Spend(TenPerSecond, null, 0, cost: 3);

        var (after, denied) = TokenBucket.Spend(TenPerSecond, low, 0, cost: 3);

        Assert.False(denied.Allowed);
        Assert.Equal(low, after);
        Assert.True(TokenBucket.Spend(TenPerSecond, after, 0, cost: 2).Decision.Allowed);
    }

    [Fact]
    public void When_the_clock_steps_back_nothing_refills_and_the_wait_covers_the_step()
    {
        var (empty, _) = TokenBucket.Spend(TenPerSecond, null, 1_000_000, cost: 5);

        var (state, decision) = TokenBucket.Spend(TenPerSecond, empty, 400_000, cost: 1);

        Assert.False(decision.Allowed);
        Assert.Equal(empty, state);
        Assert.Equal(TimeSpan.FromMilliseconds(700), decision.RetryAfter);
    }

    [Fact]
    public void Lowering_the_quota_trims_a_saved_bucket()
    {
        var (state, _) = TokenBucket.Spend(new BucketLimit(100, 10, TimeSpan.FromSeconds(1)), null, 0, 1);

        Assert.Equal(4, TokenBucket.Spend(TenPerSecond, state, 0, 1).Decision.Remaining);
    }

    [Fact]
    public void Very_frequent_polling_of_a_slow_bucket_does_not_lose_the_refill()
    {
        // One token an hour: each microsecond refills far less than a thousandth of a token. Rounding would lose it all.
        var slow = new BucketLimit(1, 1, TimeSpan.FromHours(1));
        var (state, _) = TokenBucket.Spend(slow, null, 0, 1);
        const long Hour = 3_600_000_000;
        for (var now = Hour / 1_000; now < Hour; now += Hour / 1_000)
        {
            (state, var denied) = TokenBucket.Spend(slow, state, now, 1);
            Assert.False(denied.Allowed);
        }

        Assert.True(TokenBucket.Spend(slow, state, Hour, 1).Decision.Allowed);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void No_window_ever_exceeds_the_quota_for_random_traffic(int seed)
    {
        var random = new Random(seed);
        for (var round = 0; round < 50; round++)
        {
            var limit = new BucketLimit(random.Next(1, 50), random.Next(1, 200), TimeSpan.FromSeconds(random.Next(1, 90)));
            var allowed = new List<(long, int)>();
            BucketState? state = null;
            long now = random.Next();
            for (var i = 0; i < 400; i++)
            {
                now += random.Next(4) == 0 ? random.Next(3_000_000) : random.Next(50);
                var cost = random.Next(1, Math.Min(limit.Capacity, 4) + 1);
                var (next, decision) = TokenBucket.Spend(limit, state, now, cost);
                state = next;
                if (decision.Allowed)
                {
                    allowed.Add((now, cost));
                    continue;
                }

                // The wait is exact: enough at the promised time, not enough one microsecond before.
                var retryAt = now + decision.RetryAfter.Ticks / TimeSpan.TicksPerMicrosecond;
                Assert.True(TokenBucket.Spend(limit, state, retryAt, cost).Decision.Allowed);
                Assert.False(TokenBucket.Spend(limit, state, retryAt - 1, cost).Decision.Allowed);
            }

            Assert.True(Quota.WorstExcess(limit, allowed) <= 0);
        }
    }

    [Fact]
    public void The_quota_check_used_by_these_tests_can_fail()
    {
        var full = Enumerable.Repeat((0L, 1), 5).ToList();

        Assert.Equal(0, Quota.WorstExcess(TenPerSecond, full));
        Assert.Equal(TenPerSecond.UnitsPerToken, Quota.WorstExcess(TenPerSecond, [.. full, (0L, 1)]));
        Assert.Equal(0, Quota.WorstExcess(TenPerSecond, [.. full, (100_000L, 1)]));
        Assert.True(Quota.WorstExcess(TenPerSecond, [(-0L, 1), .. full.Select(f => (9_000_000L, 1)), (9_000_001L, 1)]) > 0);
    }
}

public class BucketLimitTests
{
    [Theory]
    [InlineData(0, 1, 1000)]
    [InlineData(1, 0, 1000)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 1500)]
    [InlineData(int.MaxValue, 1, 86_400_000)]
    public void Rejects_quotas_it_cannot_keep_exactly(int capacity, int refill, int periodMs) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BucketLimit(capacity, refill, TimeSpan.FromMilliseconds(periodMs)));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(11)]
    public void Rejects_a_cost_that_is_not_positive_or_could_never_be_paid(int cost) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BucketLimit(10, 1, TimeSpan.FromSeconds(1)).PriceOf(cost));

    [Fact]
    public void Shares_add_up_to_the_original_refill_rate()
    {
        var share = new BucketLimit(10, 6, TimeSpan.FromSeconds(1)).ShareFor(3, cost: 1);

        Assert.Equal(3, share.Capacity);
        Assert.Equal(2, share.Refill / share.Period.TotalSeconds);
    }

    [Fact]
    public void A_share_can_always_pay_for_the_request_it_is_made_for() =>
        Assert.Equal(5, new BucketLimit(10, 6, TimeSpan.FromSeconds(1)).ShareFor(4, cost: 5).Capacity);
}
