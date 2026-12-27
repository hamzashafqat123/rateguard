namespace RateGuard.Core;

/// <summary>
/// A quota: a burst of up to <see cref="Capacity"/> tokens, refilled at <see cref="Refill"/> tokens per <see cref="Period"/>.
/// </summary>
/// <remarks>
/// Levels are whole numbers of units, where one token is <see cref="UnitsPerToken"/> units (the microseconds in a period).
/// One microsecond then refills exactly <see cref="Refill"/> units, so no arithmetic here or in Lua ever rounds.
/// </remarks>
public sealed record BucketLimit
{
    /// <summary>Largest range of integers a double, and so a Lua number, holds exactly.</summary>
    private const long MaxExactInteger = 1L << 53;

    public BucketLimit(int capacity, int refill, TimeSpan period)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(refill, 1);
        if (period < TimeSpan.FromSeconds(1) || period.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(period), period, "The period must be a whole number of seconds.");
        }

        var unitsPerToken = period.Ticks / TimeSpan.TicksPerMicrosecond;
        if ((Int128)capacity * unitsPerToken + refill > MaxExactInteger)
        {
            throw new ArgumentOutOfRangeException(
                nameof(capacity), capacity, "Capacity times period is too large to count exactly. Use a shorter period.");
        }

        Capacity = capacity;
        Refill = refill;
        Period = period;
        UnitsPerToken = unitsPerToken;
    }

    public int Capacity { get; }

    public int Refill { get; }

    public TimeSpan Period { get; }

    public long UnitsPerToken { get; }

    /// <summary>The level of a full bucket, in units.</summary>
    public long FullLevel => Capacity * UnitsPerToken;

    /// <summary>How long an empty bucket takes to fill.</summary>
    public TimeSpan TimeToFill => TokenBucket.Micros(TokenBucket.MicrosToGain(this, FullLevel));

    /// <summary>The price of a request in units. Rejects a cost the bucket could never pay.</summary>
    public long PriceOf(int cost)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cost, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(cost, Capacity);
        return cost * UnitsPerToken;
    }

    /// <summary>
    /// The slice of this quota one of <paramref name="instances"/> servers may use alone, without a shared store.
    /// The slices refill at exactly the original rate in total. A slice always holds at least <paramref name="cost"/>
    /// tokens, otherwise an expensive request could never pass.
    /// </summary>
    public BucketLimit ShareFor(int instances, int cost)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(instances, 1);
        return new BucketLimit(Math.Max(Capacity / instances, cost), Refill, Period * instances);
    }
}
