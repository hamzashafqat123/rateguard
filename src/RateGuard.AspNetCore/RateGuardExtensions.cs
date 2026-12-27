using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using RateGuard.Core;

namespace RateGuard.AspNetCore;

public static class RateGuardExtensions
{
    /// <summary>Registers rate limiting. <paramref name="sharedStore"/> supplies the limiter all instances share.</summary>
    public static IServiceCollection AddRateGuard(
        this IServiceCollection services,
        Func<IServiceProvider, IRateLimiter> sharedStore,
        Action<RateGuardOptions> configure)
    {
        var options = new RateGuardOptions();
        configure(options);
        options.Validate();

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(options);
        services.AddSingleton<RateGuardMetrics>();
        services.AddHostedService<RateGuardStartupCheck>();
        services.AddSingleton(provider =>
        {
            var clock = provider.GetRequiredService<TimeProvider>();
            return new GuardedLimiter(
                sharedStore(provider),
                new LocalRateLimiter(clock),
                new CircuitBreaker(options.FailuresBeforeBreak, options.BreakFor, clock),
                options.ExpectedInstances,
                provider.GetRequiredService<ILogger<GuardedLimiter>>());
        });
        return services;
    }

    /// <summary>
    /// Enforces the limits. Must come after routing, and after authentication if clients are identified by user.
    /// </summary>
    public static IApplicationBuilder UseRateGuard(this IApplicationBuilder app)
    {
        app.ApplicationServices.GetRequiredService<RateGuardOptions>().MiddlewareAdded = true;
        return app.UseMiddleware<RateGuardMiddleware>();
    }

    /// <summary>Limits a route (or a group) with a named policy. The innermost call wins.</summary>
    /// <param name="builder">The route or group.</param>
    /// <param name="policy">Name of a registered policy.</param>
    /// <param name="cost">Tokens one request spends.</param>
    public static TBuilder RequireRateGuard<TBuilder>(this TBuilder builder, string policy, int cost = 1)
        where TBuilder : IEndpointConventionBuilder
    {
        builder.Add(endpoint =>
        {
            var options = endpoint.ApplicationServices.GetRequiredService<RateGuardOptions>();
            endpoint.Metadata.Add(new RateGuardRule(options.Resolve(policy, cost), cost));
        });
        return builder;
    }
}

internal sealed record RateGuardRule(RateGuardPolicy Policy, int Cost);
