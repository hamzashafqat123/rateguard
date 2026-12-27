using RateGuard.Demo;
using RateGuard.LocalServer;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();
var settings = configuration.GetSection("Demo").Get<DemoSettings>() ?? new DemoSettings();

using var localRedis = settings.Redis.Length == 0 ? new LocalRedis() : null;
var redis = localRedis?.Endpoint ?? settings.Redis;

// Each instance is a complete web app with its own services, port and Redis connection. They share nothing in memory.
var hosted = settings.Instances.Where(i => settings.Host.Length == 0 || i.Name == settings.Host).ToList();
if (hosted.Count == 0)
{
    throw new InvalidOperationException($"Demo:Host is '{settings.Host}', which is not in Demo:Instances.");
}

// When hosting a single instance (Docker), the listening address comes from ASPNETCORE_HTTP_PORTS as usual.
var apps = hosted
    .Select(i => DemoApp.Create(i, settings.Instances, redis, localRedis, listenOn: settings.Host.Length == 0 ? i.Url : null))
    .ToList();

await Task.WhenAll(apps.Select(app => app.StartWarmAsync()));
foreach (var (instance, app) in hosted.Zip(apps))
{
    app.Logger.LogInformation("Instance {Name} is listening on {Urls}", instance.Name, string.Join(", ", app.Urls));
}

await apps[0].WaitForShutdownAsync();
await Task.WhenAll(apps.Skip(1).Select(app => app.StopAsync()));
foreach (var app in apps)
{
    await app.DisposeAsync();
}
