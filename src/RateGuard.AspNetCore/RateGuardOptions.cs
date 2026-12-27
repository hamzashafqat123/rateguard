using Microsoft.AspNetCore.Http;
using RateGuard.Core;

namespace RateGuard.AspNetCore;

/// <param name="Name">Part of the bucket key: routes that use the same policy share the client's bucket.</param>
/// <param name="Limit">The quota per client.</param>
public sealed record RateGuardPolicy(string Name, BucketLimit Limit)
{
    public WhenStoreIsDown WhenStoreIsDown { get; init; } = WhenStoreIsDown.LimitLocally;

    /// <summary>Who the request is counted against.</summary>
    public Func<HttpContext, string> ClientKey { get; init; } = ClientKeys.UserOrAddress;
}

public sealed class RateGuardOptions
{
    private readonly Dictionary<string, RateGuardPolicy> _policies = [];

    /// <summary>How many app instances run. During an outage each one hands out this fraction of a quota.</summary>
    public int ExpectedInstances { get; set; } = 1;

    /// <summary>Failures in a row before the store is left alone for a while.</summary>
    public int FailuresBeforeBreak { get; set; } = 3;

    /// <summary>How long to leave it alone before one request tries again.</summary>
    public TimeSpan BreakFor { get; set; } = TimeSpan.FromSeconds(5);

    internal bool MiddlewareAdded { get; set; }

    public RateGuardOptions AddPolicy(RateGuardPolicy policy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(policy.Name);
        if (!_policies.TryAdd(policy.Name, policy))
        {
            throw new ArgumentException($"A rate-limit policy named '{policy.Name}' already exists.", nameof(policy));
        }

        return this;
    }

    /// <summary>Finds a policy and checks that a route may use it with this cost, so mistakes surface at startup.</summary>
    internal RateGuardPolicy Resolve(string name, int cost)
    {
        if (!_policies.TryGetValue(name, out var policy))
        {
            throw new InvalidOperationException($"No rate-limit policy named '{name}' is registered.");
        }

        policy.Limit.PriceOf(cost);
        policy.Limit.ShareFor(ExpectedInstances, cost);
        return policy;
    }

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(ExpectedInstances, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(FailuresBeforeBreak, 1);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(BreakFor, TimeSpan.Zero);
    }
}
