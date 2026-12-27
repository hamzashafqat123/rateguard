using System.Diagnostics;
using RateGuard.Core;
using RateGuard.LocalServer;
using RateGuard.Redis;
using StackExchange.Redis;

// Usage: dotnet run -c Release --project bench/RateGuard.Bench [redis-endpoint]
// Without an endpoint it uses Garnet inside this process, so client and server compete for the same CPU.
using var local = args.Length == 0 ? new LocalRedis() : null;
var endpoint = local?.Endpoint ?? args[0];
Console.WriteLine($"Server: {(local is null ? endpoint : "embedded Garnet")}, {Environment.ProcessorCount} logical CPUs, .NET {Environment.Version}");

BenchmarkMaths();

const int Instances = 2;
var connections = new List<ConnectionMultiplexer>();
for (var i = 0; i < Instances; i++)
{
    connections.Add(await ConnectionMultiplexer.ConnectAsync(endpoint));
}

var options = new RedisRateLimiterOptions { Timeout = TimeSpan.FromSeconds(10) };
var limiters = connections.ConvertAll(c => new RedisRateLimiter(c, options));

Console.WriteLine($"{"scenario",-22}{"callers",8}{"checks/s",12}{"p50 ms",10}{"p99 ms",10}");
await RunAsync("warm-up (ignore)", 16, keys: 100, seconds: 2);
foreach (var callers in new[] { 1, 16, 64 })
{
    await RunAsync("one shared key", callers, keys: 1, seconds: 5);
    await RunAsync("10,000 keys", callers, keys: 10_000, seconds: 5);
}

foreach (var connection in connections)
{
    await connection.DisposeAsync();
}

return;

async Task RunAsync(string name, int callers, int keys, int seconds)
{
    var limit = new BucketLimit(1_000, 1_000, TimeSpan.FromSeconds(1));
    var run = Guid.NewGuid().ToString("N");
    var watch = Stopwatch.StartNew();
    var perCaller = await Task.WhenAll(Enumerable.Range(0, callers).Select(caller => Task.Run(async () =>
    {
        var random = new Random(caller);
        var times = new List<long>(100_000);
        while (watch.Elapsed.TotalSeconds < seconds)
        {
            var started = Stopwatch.GetTimestamp();
            await limiters[caller % Instances].SpendAsync($"{run}:{random.Next(keys)}", limit);
            times.Add(Stopwatch.GetTimestamp() - started);
        }

        return times;
    })));
    var elapsed = watch.Elapsed.TotalSeconds;

    var all = perCaller.SelectMany(t => t).Order().ToArray();
    Console.WriteLine($"{name,-22}{callers,8}{all.Length / elapsed,12:N0}{Milliseconds(0.50),10:F3}{Milliseconds(0.99),10:F3}");

    double Milliseconds(double quantile) =>
        all[(int)(quantile * (all.Length - 1))] * 1000.0 / Stopwatch.Frequency;
}

static void BenchmarkMaths()
{
    const int Rounds = 20_000_000;
    var limit = new BucketLimit(100, 50, TimeSpan.FromSeconds(1));
    BucketState? state = null;
    var allowed = 0;
    var watch = new Stopwatch();
    foreach (var measured in new[] { false, true })
    {
        watch.Restart();
        for (var i = 0; i < Rounds; i++)
        {
            (state, var decision) = TokenBucket.Spend(limit, state, i, 1);
            allowed += decision.Allowed ? 1 : 0;
        }
    }

    Console.WriteLine($"Pure bucket maths: {watch.Elapsed.TotalNanoseconds / Rounds:F1} ns per decision ({allowed} allowed)");
}
