using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using RateGuard.Demo;

namespace RateGuard.Tests;

/// <summary>Two complete web apps on real ports, sharing one server, called over HTTP.</summary>
[Collection(RedisFixture.Collection)]
public class DemoTests(RedisFixture redis) : IAsyncLifetime
{
    private readonly List<WebApplication> _apps = [];
    private readonly HttpClient _http = new();

    public async Task InitializeAsync()
    {
        List<DemoInstance> instances = [new() { Name = "A", Url = FreeUrl() }, new() { Name = "B", Url = FreeUrl() }];
        foreach (var instance in instances)
        {
            var app = DemoApp.Create(instance, instances, redis.Endpoint, localRedis: null, instance.Url);
            await app.StartWarmAsync();
            _apps.Add(app);
        }

        _http.BaseAddress = new Uri(instances[0].Url);
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        foreach (var app in _apps)
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Two_web_apps_share_one_quota_over_http()
    {
        var client = $"t-{Guid.NewGuid():N}"[..20];
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var response = await _http.PostAsJsonAsync("/demo/burst", new { client, route = "search", requests = 60 });
        var calls = (await response.Content.ReadFromJsonAsync<List<CallResult>>())!;
        var ceiling = 20 + 2 * watch.Elapsed.TotalSeconds;

        Assert.Equal(["A", "B"], calls.Select(c => c.Instance).Distinct().Order());
        Assert.All(calls, c => Assert.True(c.Status is 200 or 429, $"Unexpected status {c.Status}"));
        // A check that misses the 250 ms deadline falls back to a local bucket; only shared answers carry the guarantee.
        Assert.True(calls.Count(c => c.Status == 200 && c.DecidedBy == "Shared") <= ceiling);
        if (calls.All(c => c.DecidedBy == "Shared"))
        {
            Assert.True(calls.Count(c => c.Status == 200) >= 20);
        }
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/health")]
    [InlineData("/demo/state")]
    public async Task Pages_load(string path) =>
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync(path)).StatusCode);

    [Fact]
    public async Task Bad_input_is_explained()
    {
        var response = await _http.PostAsJsonAsync("/demo/burst", new { client = "no spaces!", route = "nope", requests = 1000 });
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(3, problem.GetProperty("errors").EnumerateObject().Count());
    }

    private static string FreeUrl()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return $"http://{listener.LocalEndpoint}";
    }
}
