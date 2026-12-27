using System.Diagnostics.Metrics;
using RateGuard.Core;

namespace RateGuard.AspNetCore;

/// <summary>Counts decisions on the meter "RateGuard", for OpenTelemetry or <c>dotnet-counters</c>.</summary>
public sealed class RateGuardMetrics
{
    private readonly Counter<long> _decisions;

    public RateGuardMetrics(IMeterFactory meters)
    {
        _decisions = meters.Create("RateGuard").CreateCounter<long>(
            "rateguard.decisions", description: "Rate-limit decisions by policy, outcome and who decided.");
    }

    internal void Record(string policy, RateDecision decision) => _decisions.Add(
        1,
        new KeyValuePair<string, object?>("policy", policy),
        new KeyValuePair<string, object?>("allowed", decision.Allowed),
        new KeyValuePair<string, object?>("source", decision.Source.ToString()));
}
