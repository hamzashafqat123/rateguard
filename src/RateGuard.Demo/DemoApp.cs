using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using RateGuard.AspNetCore;
using RateGuard.Core;
using RateGuard.LocalServer;
using RateGuard.Redis;
using StackExchange.Redis;

namespace RateGuard.Demo;

/// <summary>Builds one app instance: the sample API, plus the endpoints the demo page uses.</summary>
public static class DemoApp
{
    public static readonly BucketLimit ApiLimit = new(capacity: 20, refill: 2, period: TimeSpan.FromSeconds(1));
    public static readonly BucketLimit PaymentsLimit = new(capacity: 5, refill: 1, period: TimeSpan.FromSeconds(2));

    /// <param name="self">The instance to build.</param>
    /// <param name="all">Every instance sharing the quota, including this one.</param>
    /// <param name="redis">Connection string of the shared store.</param>
    /// <param name="localRedis">The in-process server, if there is one: lets the page stop and start it.</param>
    /// <param name="listenOn">Address to bind, or null to use the usual ASP.NET Core settings.</param>
    public static WebApplication Create(
        DemoInstance self, IReadOnlyList<DemoInstance> all, string redis, LocalRedis? localRedis, string? listenOn)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(DemoApp).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        if (listenOn is not null)
        {
            builder.WebHost.UseUrls(listenOn);
        }

        builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var config = ConfigurationOptions.Parse(redis);
            config.AbortOnConnectFail = false; // Start even if Redis is down, and keep reconnecting.
            config.BacklogPolicy = BacklogPolicy.FailFast; // Do not queue checks while disconnected.
            config.ReconnectRetryPolicy = new LinearRetry(1000);
            config.ConnectTimeout = 2000;
            return ConnectionMultiplexer.Connect(config);
        });
        builder.Services.AddSingleton(provider => new RedisRateLimiter(provider.GetRequiredService<IConnectionMultiplexer>()));
        builder.Services.AddRateGuard(
            provider => provider.GetRequiredService<RedisRateLimiter>(),
            options =>
            {
                options.ExpectedInstances = all.Count;
                options.BreakFor = TimeSpan.FromSeconds(3);
                options.AddPolicy(new RateGuardPolicy("api", ApiLimit) { ClientKey = SimulatedClient });
                options.AddPolicy(new RateGuardPolicy("payments", PaymentsLimit)
                {
                    ClientKey = SimulatedClient,
                    WhenStoreIsDown = WhenStoreIsDown.Reject,
                });
            });

        builder.Services.AddProblemDetails();
        builder.Services.AddHttpClient();
        builder.Services.AddSingleton(provider => new DemoTraffic(all, provider.GetRequiredService<IHttpClientFactory>()));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(o => o.IncludeXmlComments(
            Path.Combine(AppContext.BaseDirectory, $"{Assembly.GetExecutingAssembly().GetName().Name}.xml")));

        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseSwagger();
        app.UseSwaggerUI();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.UseRouting();
        app.Use(ShowWhoDecided);
        app.UseRateGuard();

        var api = app.MapGroup("/api").WithTags("Sample API").RequireRateGuard("api");
        api.MapGet("/search", ([FromHeader(Name = "X-Client-Id")] string? client) => Served(self, "search", client))
            .WithSummary("Costs 1 token. Limited locally if Redis is down.");
        api.MapGet("/report", ([FromHeader(Name = "X-Client-Id")] string? client) => Served(self, "report", client))
            .RequireRateGuard("api", cost: 5)
            .WithSummary("Costs 5 tokens from the same bucket as /api/search.");
        api.MapGet("/payments", ([FromHeader(Name = "X-Client-Id")] string? client) => Served(self, "payments", client))
            .RequireRateGuard("payments")
            .WithSummary("Has its own bucket. Refused with 503 if Redis is down.");

        app.MapGet("/health", () => Results.Ok(new { status = "ok", instance = self.Name })).WithTags("Demo");
        app.MapGet("/demo/instance", (GuardedLimiter limiter, IConnectionMultiplexer connection) =>
                new InstanceStatus(self.Name, limiter.Breaker.State.ToString(), connection.IsConnected))
            .WithTags("Demo");
        app.MapDemoEndpoints(localRedis);
        return app;
    }

    /// <summary>
    /// Starts the app with a warm limiter. The first check pays for the connection, JIT compilation and loading the
    /// script; done during a request it could miss the deadline and look like an outage.
    /// </summary>
    public static async Task StartWarmAsync(this WebApplication app)
    {
        for (var i = 0; i < 3; i++)
        {
            try
            {
                await app.Services.GetRequiredService<RedisRateLimiter>().SpendAsync("warm-up", ApiLimit);
            }
            catch (LimiterUnavailableException e)
            {
                app.Logger.LogWarning(e, "Redis is not answering yet; starting anyway");
            }
        }

        await app.StartAsync();
    }

    /// <summary>
    /// Trusts a header so the page can play several clients. Never do this in a real service: use the default key.
    /// </summary>
    private static string SimulatedClient(HttpContext context) =>
        context.Request.Headers["X-Client-Id"].ToString() is { Length: > 0 } id ? $"demo:{id}" : ClientKeys.UserOrAddress(context);

    private static Task ShowWhoDecided(HttpContext context, RequestDelegate next)
    {
        context.Response.OnStarting(() =>
        {
            if (context.Features.Get<RateGuardFeature>() is { } feature)
            {
                context.Response.Headers[DemoTraffic.SourceHeader] = feature.Decision.Source.ToString();
            }

            return Task.CompletedTask;
        });
        return next(context);
    }

    private static ServedBy Served(DemoInstance self, string route, string? client) =>
        new(self.Name, route, client ?? "(by address)");
}

public sealed record ServedBy(string Instance, string Route, string Client);

public sealed record InstanceStatus(string Name, string Breaker, bool RedisConnected);
