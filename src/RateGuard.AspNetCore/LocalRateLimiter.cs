using RateGuard.Core;

namespace RateGuard.AspNetCore;

/// <summary>Buckets in this process's memory. Used while the shared store is down.</summary>
public sealed class LocalRateLimiter(TimeProvider clock, int maxBuckets = 10_000) : IRateLimiter
{
    private const string OverflowKey = "";
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(1);

    private readonly Dictionary<(string Key, BucketLimit Limit), (BucketState State, long FullAt)> _buckets = [];
    private readonly object _gate = new();
    private readonly long _start = clock.GetTimestamp();
    private long _nextSweep;

    public int BucketCount
    {
        get
        {
            lock (_gate)
            {
                return _buckets.Count;
            }
        }
    }

    public ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost = 1)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        lock (_gate)
        {
            // Monotonic, so a change to the machine's wall clock has no effect. Read under the lock to stay in order.
            var now = clock.GetElapsedTime(_start).Ticks / TimeSpan.TicksPerMicrosecond;
            if (now >= _nextSweep)
            {
                DropFullBuckets(now);
            }

            var id = (key, limit);
            if (!_buckets.ContainsKey(id) && _buckets.Count >= maxBuckets)
            {
                // Memory is capped even if someone invents endless clients: the newcomers share one bucket.
                id = (OverflowKey, limit);
            }

            BucketState? saved = _buckets.TryGetValue(id, out var bucket) ? bucket.State : null;
            var (state, decision) = TokenBucket.Spend(limit, saved, now, cost);
            if (decision.Allowed)
            {
                _buckets[id] = (state, now + decision.FullAfter.Ticks / TimeSpan.TicksPerMicrosecond);
            }

            return ValueTask.FromResult(decision);
        }
    }

    /// <summary>A bucket that has refilled is the same as one never seen.</summary>
    private void DropFullBuckets(long now)
    {
        foreach (var (id, bucket) in _buckets)
        {
            if (bucket.FullAt <= now)
            {
                _buckets.Remove(id);
            }
        }

        _nextSweep = now + SweepInterval.Ticks / TimeSpan.TicksPerMicrosecond;
    }
}
