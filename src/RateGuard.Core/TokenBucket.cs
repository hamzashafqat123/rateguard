namespace RateGuard.Core;

/// <summary>What is stored per client: the level (in units) and the clock reading it was true at.</summary>
public readonly record struct BucketState(long Level, long AtMicros);

/// <summary>
/// The token-bucket arithmetic. No I/O and no clock: the caller passes the time in.
/// <c>spend.lua</c> makes the same decision inside Redis, and a test replays its answers against this class.
/// </summary>
public static class TokenBucket
{
    /// <param name="limit">The quota.</param>
    /// <param name="saved">The stored state, or null for a client not seen before (or fully refilled and forgotten).</param>
    /// <param name="nowMicros">Current time. If it is behind the saved time, no refill happens until it catches up.</param>
    /// <param name="cost">Tokens to spend.</param>
    public static (BucketState State, RateDecision Decision) Spend(
        BucketLimit limit, BucketState? saved, long nowMicros, int cost)
    {
        var price = limit.PriceOf(cost);
        var current = Refill(limit, saved, nowMicros);
        var allowed = current.Level >= price;
        if (allowed)
        {
            current = current with { Level = current.Level - price };
        }

        return (current, Describe(limit, current, nowMicros, cost, allowed, DecisionSource.Local));
    }

    /// <summary>Turns the state left behind by a spend into the answer callers need.</summary>
    public static RateDecision Describe(
        BucketLimit limit, BucketState after, long nowMicros, int cost, bool allowed, DecisionSource source)
    {
        // Positive only when the clock stepped backwards: nothing refills until it passes the saved time again.
        var clockLag = Math.Max(0, after.AtMicros - nowMicros);
        var retry = allowed ? 0 : clockLag + MicrosToGain(limit, limit.PriceOf(cost) - after.Level);
        var full = after.Level == limit.FullLevel ? 0 : clockLag + MicrosToGain(limit, limit.FullLevel - after.Level);

        return new RateDecision(
            allowed,
            limit.Capacity,
            (int)(after.Level / limit.UnitsPerToken),
            Micros(retry),
            Micros(full),
            nowMicros,
            source);
    }

    /// <summary>Microseconds until <paramref name="units"/> have refilled, rounded up.</summary>
    internal static long MicrosToGain(BucketLimit limit, long units) => (units + limit.Refill - 1) / limit.Refill;

    /// <summary>TimeSpan.FromMicroseconds goes through a double; this does not.</summary>
    internal static TimeSpan Micros(long value) => new(value * TimeSpan.TicksPerMicrosecond);

    private static BucketState Refill(BucketLimit limit, BucketState? saved, long nowMicros)
    {
        if (saved is not { } state)
        {
            return new BucketState(limit.FullLevel, nowMicros);
        }

        // The quota may have been lowered since the state was saved.
        var level = Math.Min(state.Level, limit.FullLevel);
        if (nowMicros <= state.AtMicros)
        {
            return new BucketState(level, state.AtMicros);
        }

        // Compare before multiplying, so a client idle for years cannot overflow.
        var elapsed = nowMicros - state.AtMicros;
        level = elapsed >= MicrosToGain(limit, limit.FullLevel - level) ? limit.FullLevel : level + elapsed * limit.Refill;
        return new BucketState(level, nowMicros);
    }
}
