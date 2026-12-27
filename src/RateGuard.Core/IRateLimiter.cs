namespace RateGuard.Core;

public interface IRateLimiter
{
    /// <summary>Tries to spend <paramref name="cost"/> tokens from the bucket named <paramref name="key"/>.</summary>
    /// <exception cref="LimiterUnavailableException">The store could not answer. The tokens may or may not have been spent.</exception>
    ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost = 1);
}

public enum DecisionSource
{
    /// <summary>Decided by the shared store: the quota holds across every instance.</summary>
    Shared,

    /// <summary>Decided by this process alone.</summary>
    Local,

    /// <summary>The shared store was down and the failure policy decided. The counts carry no information.</summary>
    Unavailable,
}

/// <param name="Allowed">Whether the request may proceed.</param>
/// <param name="Capacity">Size of the bucket.</param>
/// <param name="Remaining">Whole tokens left after this decision.</param>
/// <param name="RetryAfter">When denied, how long until the same request would fit if nobody else spends.</param>
/// <param name="FullAfter">How long until the bucket is full again.</param>
/// <param name="ClockMicros">The clock reading the decision was based on.</param>
/// <param name="Source">Who decided.</param>
public readonly record struct RateDecision(
    bool Allowed,
    int Capacity,
    int Remaining,
    TimeSpan RetryAfter,
    TimeSpan FullAfter,
    long ClockMicros,
    DecisionSource Source);

public sealed class LimiterUnavailableException(string message, Exception inner) : Exception(message, inner);
