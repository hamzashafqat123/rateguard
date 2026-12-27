using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Hosting;

namespace RateGuard.AspNetCore;

/// <summary>
/// ASP.NET Core builds endpoints on first use, so a misspelt policy would only fail once traffic arrives, and a forgotten
/// <c>UseRateGuard()</c> would silently limit nothing. This makes both stop the app from starting.
/// </summary>
internal sealed class RateGuardStartupCheck(EndpointDataSource endpoints, RateGuardOptions options) : IHostedLifecycleService
{
    public Task StartedAsync(CancellationToken cancellationToken)
    {
        // Reading the list builds every endpoint, which runs the checks in RequireRateGuard.
        var limited = endpoints.Endpoints.FirstOrDefault(e => e.Metadata.GetMetadata<RateGuardRule>() is not null);
        if (limited is not null && !options.MiddlewareAdded)
        {
            throw new InvalidOperationException(
                $"'{limited.DisplayName}' requires a rate limit, but the app never calls UseRateGuard().");
        }

        return Task.CompletedTask;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
