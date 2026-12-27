using System.Net;
using System.Net.Sockets;
using Garnet;

namespace RateGuard.LocalServer;

/// <summary>
/// Microsoft Garnet, a server that speaks the Redis protocol, running inside this process on a loopback port.
/// It stands in for Redis in the demo, the benchmark and local tests. CI also runs the tests against real Redis.
/// </summary>
public sealed class LocalRedis : IDisposable
{
    private readonly bool _atomicScripts;
    private readonly object _gate = new();
    private GarnetServer? _server;

    /// <param name="atomicScripts">
    /// Garnet is multi-threaded and only runs a script as one step when told to lock its keys. Real Redis always does.
    /// Passing false exists to demonstrate what goes wrong without that.
    /// </param>
    public LocalRedis(bool atomicScripts = true)
    {
        _atomicScripts = atomicScripts;
        Port = FreePort();
        Start();
    }

    public int Port { get; }

    public string Endpoint => $"127.0.0.1:{Port}";

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _server is not null;
            }
        }
    }

    /// <summary>Starts an empty server on the same port. Does nothing if it is running.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_server is not null)
            {
                return;
            }

            List<string> args =
            [
                "--bind", "127.0.0.1", "--port", Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "--lua", "--memory", "16m", "--page", "1m", "--index", "1m", "-q",
            ];
            if (_atomicScripts)
            {
                args.Add("--lua-transaction-mode");
            }

            var server = new GarnetServer([.. args]);
            server.Start();
            _server = server;
        }
    }

    /// <summary>Stops the server, closes its connections and loses its data, like a crashed Redis without persistence.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _server?.Dispose();
            _server = null;
        }
    }

    public void Dispose() => Stop();

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
