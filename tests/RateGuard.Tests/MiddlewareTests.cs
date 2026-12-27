using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using RateGuard.AspNetCore;
using RateGuard.Core;

namespace RateGuard.Tests;

public class MiddlewareTests
{
    private readonly ManualClock _clock = new();

    [Fact]
    public async Task Allowed_responses_carry_the_quota_headers()
    {
        await using var app = await StartAsync();

        var response = await SendAsync(app, "/cheap", "ann");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("10", Header(response, "RateLimit-Limit"));
        Assert.Equal("9", Header(response, "RateLimit-Remaining"));
        Assert.Equal("1", Header(response, "RateLimit-Reset"));
        Assert.Equal("10;w=5", Header(response, "RateLimit-Policy"));
        Assert.Null(response.Headers.RetryAfter);
    }

    [Fact]
    public async Task Over_quota_gets_429_problem_json_and_waiting_as_told_works()
    {
        await using var app = await StartAsync();
        await SendAsync(app, "/dear", "ann");
        await SendAsync(app, "/dear", "ann");

        var response = await SendAsync(app, "/dear", "ann");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(429, problem.GetProperty("status").GetInt32());
        Assert.Equal("api", problem.GetProperty("policy").GetString());
        Assert.Equal(3, problem.GetProperty("retryAfterSeconds").GetInt64()); // Five tokens at two a second is 2.5 s.
        Assert.Equal("3", Header(response, "Retry-After"));
        Assert.Equal("3", Header(response, "RateLimit-Reset"));

        _clock.Advance(response.Headers.RetryAfter!.Delta!.Value);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(app, "/dear", "ann")).StatusCode);
    }

    [Fact]
    public async Task Routes_on_one_policy_share_a_bucket_and_clients_do_not()
    {
        await using var app = await StartAsync();
        await SendAsync(app, "/dear", "ann");

        Assert.Equal("4", Header(await SendAsync(app, "/cheap", "ann"), "RateLimit-Remaining"));
        Assert.Equal("9", Header(await SendAsync(app, "/cheap", "bob"), "RateLimit-Remaining"));
    }

    [Fact]
    public async Task Routes_without_a_policy_are_left_alone()
    {
        await using var app = await StartAsync();

        var response = await SendAsync(app, "/free", "ann");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Null(Header(response, "RateLimit-Limit"));
    }

    [Fact]
    public async Task When_the_store_is_down_a_strict_route_answers_503_and_an_open_route_200()
    {
        await using var app = await StartAsync(new DownStore());

        var strict = await SendAsync(app, "/strict", "ann");
        var open = await SendAsync(app, "/open", "ann");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, strict.StatusCode);
        Assert.Equal("application/problem+json", strict.Content.Headers.ContentType?.MediaType);
        Assert.Equal("1", Header(strict, "Retry-After"));
        Assert.Null(Header(strict, "RateLimit-Limit"));
        Assert.Equal(HttpStatusCode.OK, open.StatusCode);
        Assert.Null(Header(open, "RateLimit-Limit"));
    }

    [Theory]
    [InlineData("missing", 1)]
    [InlineData("api", 0)]
    [InlineData("api", 11)]
    public async Task A_route_with_an_unknown_policy_or_impossible_cost_fails_at_startup(string policy, int cost) =>
        await Assert.ThrowsAnyAsync<Exception>(() => StartAsync(map: app => app.MapGet("/bad", () => "").RequireRateGuard(policy, cost)));

    [Fact]
    public async Task Forgetting_the_middleware_fails_at_startup_instead_of_limiting_nothing()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRateGuard(_ => new DownStore(), o => o.AddPolicy(new RateGuardPolicy("api", new BucketLimit(1, 1, TimeSpan.FromSeconds(1)))));
        await using var app = builder.Build();
        app.MapGet("/", () => "ok").RequireRateGuard("api");

        await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync());
    }

    [Theory]
    [InlineData("203.0.113.9", "203.0.113.9")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData(null, "unknown")]
    public void Anonymous_callers_are_known_by_network(string? address, string expected) =>
        Assert.Equal(expected, ClientKeys.Network(address is null ? null : IPAddress.Parse(address)));

    [Fact]
    public void Signed_in_callers_are_known_by_user_id_wherever_they_connect_from()
    {
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "42")], "test")),
        };

        Assert.Equal("user:42", ClientKeys.UserOrAddress(context));
    }

    private async Task<WebApplication> StartAsync(IRateLimiter? store = null, Action<WebApplication>? map = null)
    {
        var limit = new BucketLimit(10, 2, TimeSpan.FromSeconds(1));
        static string Client(HttpContext c) => c.Request.Headers["X-Client"].ToString();

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddRateGuard(_ => store ?? new LocalRateLimiter(_clock), options => options
            .AddPolicy(new RateGuardPolicy("api", limit) { ClientKey = Client })
            .AddPolicy(new RateGuardPolicy("strict", limit) { ClientKey = Client, WhenStoreIsDown = WhenStoreIsDown.Reject })
            .AddPolicy(new RateGuardPolicy("open", limit) { ClientKey = Client, WhenStoreIsDown = WhenStoreIsDown.Allow }));

        var app = builder.Build();
        app.UseRouting();
        app.UseRateGuard();
        var group = app.MapGroup("").RequireRateGuard("api");
        group.MapGet("/cheap", () => "ok");
        group.MapGet("/dear", () => "ok").RequireRateGuard("api", cost: 5);
        group.MapGet("/strict", () => "ok").RequireRateGuard("strict");
        group.MapGet("/open", () => "ok").RequireRateGuard("open");
        app.MapGet("/free", () => "ok");
        map?.Invoke(app);
        await app.StartAsync();
        return app;
    }

    private static async Task<HttpResponseMessage> SendAsync(WebApplication app, string path, string client)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("X-Client", client);
        return await app.GetTestClient().SendAsync(request);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.Single() : null;

    private sealed class DownStore : IRateLimiter
    {
        public ValueTask<RateDecision> SpendAsync(string key, BucketLimit limit, int cost = 1) =>
            throw new LimiterUnavailableException("down", new TimeoutException());
    }
}
