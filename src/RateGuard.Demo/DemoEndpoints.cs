using System.Text.RegularExpressions;
using RateGuard.Core;
using RateGuard.LocalServer;

namespace RateGuard.Demo;

/// <param name="Client">Letters, digits and dashes, up to 32.</param>
/// <param name="Route">search, report or payments.</param>
/// <param name="Requests">How many to send at once, 1 to 60.</param>
public sealed record BurstRequest(string? Client, string? Route, int Requests);

internal static partial class DemoEndpoints
{
    private static readonly string[] Routes = ["search", "report", "payments"];

    public static void MapDemoEndpoints(this WebApplication app, LocalRedis? localRedis)
    {
        var demo = app.MapGroup("/demo").WithTags("Demo");

        demo.MapGet("/state", async (DemoTraffic traffic, CancellationToken cancel) => Results.Ok(new
        {
            canStopRedis = localRedis is not null,
            instances = await traffic.StatusAsync(cancel),
            limits = new { search = Describe(DemoApp.ApiLimit), payments = Describe(DemoApp.PaymentsLimit) },
        })).WithSummary("Quotas, instances and circuit breakers.");

        demo.MapPost("/burst", async (BurstRequest body, DemoTraffic traffic, CancellationToken cancel) =>
        {
            var errors = new Dictionary<string, string[]>();
            if (body.Client is null || !ClientName().IsMatch(body.Client))
            {
                errors["client"] = ["Use 1 to 32 letters, digits or dashes."];
            }

            if (!Routes.Contains(body.Route))
            {
                errors["route"] = [$"Must be one of: {string.Join(", ", Routes)}."];
            }

            if (body.Requests is < 1 or > 60)
            {
                errors["requests"] = ["Must be between 1 and 60."];
            }

            return errors.Count > 0
                ? Results.ValidationProblem(errors)
                : Results.Ok(await traffic.BurstAsync(body.Client!, body.Route!, body.Requests, cancel));
        }).WithSummary("Sends parallel requests for one client, spread over every instance.");

        demo.MapPost("/redis/{action}", (string action) =>
        {
            if (localRedis is null)
            {
                return Results.Problem(
                    "This demo uses an external Redis. Stop that server instead.", statusCode: StatusCodes.Status409Conflict);
            }

            switch (action)
            {
                case "stop":
                    localRedis.Stop();
                    return Results.NoContent();
                case "start":
                    localRedis.Start();
                    return Results.NoContent();
                default:
                    return Results.Problem("Use 'stop' or 'start'.", statusCode: StatusCodes.Status404NotFound);
            }
        }).WithSummary("Really stops or starts the in-process store.");
    }

    private static object Describe(BucketLimit limit) => new
    {
        limit.Capacity,
        refillPerSecond = limit.Refill / limit.Period.TotalSeconds,
    };

    [GeneratedRegex("^[A-Za-z0-9-]{1,32}$")]
    private static partial Regex ClientName();
}
