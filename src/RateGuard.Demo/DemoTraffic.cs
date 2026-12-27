using System.Net;

namespace RateGuard.Demo;

public sealed record CallResult(string Instance, int Status, int? Remaining, string? DecidedBy);

/// <summary>Sends real HTTP requests to every instance at once, the way a load balancer would spread them.</summary>
public sealed class DemoTraffic(IReadOnlyList<DemoInstance> instances, IHttpClientFactory http)
{
    public const string SourceHeader = "X-Demo-Decided-By";

    private int _next;

    public async Task<IReadOnlyList<CallResult>> BurstAsync(
        string client, string route, int requests, CancellationToken cancel)
    {
        // Round robin that carries on between bursts, so single requests alternate too.
        var first = (uint)Interlocked.Add(ref _next, requests);
        var calls = Enumerable.Range(0, requests)
            .Select(i => CallAsync(instances[(int)((first + i) % instances.Count)], client, route, cancel));
        return await Task.WhenAll(calls);
    }

    public async Task<IReadOnlyList<InstanceStatus>> StatusAsync(CancellationToken cancel) =>
        await Task.WhenAll(instances.Select(async instance =>
        {
            try
            {
                using var client = http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(3);
                return (await client.GetFromJsonAsync<InstanceStatus>($"{instance.Url}/demo/instance", cancel))!;
            }
            catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancel.IsCancellationRequested))
            {
                return new InstanceStatus(instance.Name, "Unreachable", false);
            }
        }));

    private async Task<CallResult> CallAsync(DemoInstance target, string client, string route, CancellationToken cancel)
    {
        using var sender = http.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{target.Url}/api/{route}");
        request.Headers.Add("X-Client-Id", client);
        try
        {
            using var response = await sender.SendAsync(request, cancel);
            return new CallResult(
                target.Name,
                (int)response.StatusCode,
                int.TryParse(Header(response, "RateLimit-Remaining"), out var remaining) ? remaining : null,
                Header(response, SourceHeader));
        }
        catch (HttpRequestException)
        {
            return new CallResult(target.Name, (int)HttpStatusCode.BadGateway, null, null);
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}
