using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using RateGuard.Core;

namespace RateGuard.AspNetCore;

/// <summary>The decision made for the current request, for later middleware and handlers.</summary>
public sealed record RateGuardFeature(string Policy, RateDecision Decision);

internal sealed class RateGuardMiddleware(RequestDelegate next, GuardedLimiter limiter, RateGuardMetrics metrics)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<RateGuardRule>() is not { } rule)
        {
            await next(context);
            return;
        }

        var policy = rule.Policy;
        var key = $"{policy.Name}:{Fingerprint(policy.ClientKey(context))}";
        var decision = await limiter.SpendAsync(key, policy.Limit, rule.Cost, policy.WhenStoreIsDown);

        metrics.Record(policy.Name, decision);
        context.Features.Set(new RateGuardFeature(policy.Name, decision));
        if (decision.Source != DecisionSource.Unavailable)
        {
            WriteQuotaHeaders(context.Response.Headers, decision, policy.Limit);
        }

        if (decision.Allowed)
        {
            await next(context);
            return;
        }

        await RefuseAsync(context, policy.Name, decision);
    }

    /// <summary>
    /// Hashed because the client key may be a secret (an API key) or huge, and Redis keys show up in logs and tools.
    /// </summary>
    private static string Fingerprint(string clientKey) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(clientKey)).AsSpan(0, 16));

    /// <summary>
    /// Header names from draft-ietf-httpapi-ratelimit-headers-06. The advertised window is the time an empty bucket takes
    /// to fill, because over that time the bucket really does hand out <c>Capacity</c> tokens.
    /// </summary>
    private static void WriteQuotaHeaders(IHeaderDictionary headers, RateDecision decision, BucketLimit limit)
    {
        // The draft asks for Reset to point at the same moment as Retry-After when both are sent.
        var reset = decision.Allowed ? decision.FullAfter : decision.RetryAfter;
        headers["RateLimit-Limit"] = Text(decision.Capacity);
        headers["RateLimit-Remaining"] = Text(decision.Remaining);
        headers["RateLimit-Reset"] = Text(WholeSeconds(reset));
        headers["RateLimit-Policy"] = $"{Text(limit.Capacity)};w={Text(WholeSeconds(limit.TimeToFill))}";
    }

    private static async Task RefuseAsync(HttpContext context, string policy, RateDecision decision)
    {
        var overQuota = decision.Source != DecisionSource.Unavailable;
        var retryAfter = Math.Max(1, WholeSeconds(decision.RetryAfter));

        // A client that did nothing wrong should not be told it sent too much, so a store outage is 503, not 429.
        var problem = new ProblemDetails
        {
            Status = overQuota ? StatusCodes.Status429TooManyRequests : StatusCodes.Status503ServiceUnavailable,
            Title = overQuota ? "Too many requests" : "Rate limiter unavailable",
            Type = overQuota
                ? "https://www.rfc-editor.org/rfc/rfc6585#section-4"
                : "https://www.rfc-editor.org/rfc/rfc9110#section-15.6.4",
            Detail = overQuota
                ? $"The quota for '{policy}' is used up. Try again in {retryAfter} s."
                : $"This route needs the rate limiter, which cannot be reached. Try again in {retryAfter} s.",
            Instance = context.Request.Path,
            Extensions = { ["policy"] = policy, ["retryAfterSeconds"] = retryAfter },
        };

        context.Response.StatusCode = problem.Status.Value;
        context.Response.Headers.RetryAfter = Text(retryAfter);
        await context.Response.WriteAsJsonAsync(
            problem, options: null, contentType: "application/problem+json", context.RequestAborted);
    }

    /// <summary>Rounded up: a client that waits this long must not be too early.</summary>
    private static long WholeSeconds(TimeSpan time) =>
        (time.Ticks + TimeSpan.TicksPerSecond - 1) / TimeSpan.TicksPerSecond;

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
}
