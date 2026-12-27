using Microsoft.Extensions.Logging;
using RateGuard.Core;

namespace RateGuard.AspNetCore;

/// <summary>What to do with a request when the shared store cannot answer.</summary>
public enum WhenStoreIsDown
{
    /// <summary>Limit it with a bucket in this process, sized as this instance's share of the quota.</summary>
    LimitLocally,

    /// <summary>Let it through unlimited (fail open).</summary>
    Allow,

    /// <summary>Refuse it with 503 (fail closed).</summary>
    Reject,
}

/// <summary>Asks the shared store, and falls back to the policy's choice when the store is down.</summary>
public sealed class GuardedLimiter(
    IRateLimiter shared,
    LocalRateLimiter local,
    CircuitBreaker breaker,
    int expectedInstances,
    ILogger<GuardedLimiter> logger)
{
    public CircuitBreaker Breaker => breaker;

    public async ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost, WhenStoreIsDown whenDown)
    {
        limit.PriceOf(cost); // A bad cost is the caller's bug, not a store failure.

        if (breaker.TryEnter(out var ticket))
        {
            var answered = false;
            try
            {
                var decision = await shared.SpendAsync(key, limit, cost);
                answered = true;
                return decision;
            }
            catch (LimiterUnavailableException e)
            {
                logger.LogDebug(e, "Shared rate-limit store failed");
            }
            finally
            {
                // In finally so that no exception type can leave the breaker waiting for its trial call forever.
                if (breaker.Report(ticket, answered))
                {
                    logger.LogWarning(
                        "Rate-limit store is {Status}; the circuit breaker is now {State}",
                        answered ? "back" : "down",
                        breaker.State);
                }
            }
        }

        if (whenDown == WhenStoreIsDown.LimitLocally)
        {
            return await local.SpendAsync(key, limit.ShareFor(expectedInstances, cost), cost);
        }

        var retryAfter = breaker.TimeToTrial;
        return new RateDecision(
            whenDown == WhenStoreIsDown.Allow, limit.Capacity, 0, retryAfter, retryAfter, 0, DecisionSource.Unavailable);
    }
}
