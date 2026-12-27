namespace RateGuard.Demo;

public sealed class DemoSettings
{
    /// <summary>StackExchange.Redis connection string. Empty means: run Garnet inside this process.</summary>
    public string Redis { get; set; } = "";

    /// <summary>Every app instance that shares the quota.</summary>
    public List<DemoInstance> Instances { get; set; } = [];

    /// <summary>Which instance this process hosts. Empty means all of them, which is how the local demo runs.</summary>
    public string Host { get; set; } = "";
}

public sealed class DemoInstance
{
    public string Name { get; set; } = "";

    /// <summary>Address other instances reach it at.</summary>
    public string Url { get; set; } = "";
}
