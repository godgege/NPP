namespace NPP.Routing;

public sealed class RoutingPreferences
{
    public bool AutoStart { get; set; } = true;
    public string ProxyHost { get; set; } = "127.0.0.1";
    public string ProxyPort { get; set; } = "10808";
    public bool UseLocalhost { get; set; } = true;
    public RoutingOptions Advanced { get; set; } = new();
    public List<string> ApplicationDirectories { get; set; } = [];
    public Dictionary<string, List<string>> ProcessGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record RoutingOptions
{
    public bool EnableUdp { get; set; } = true;
    public bool IncludeChildProcesses { get; set; }
    public bool BypassLan { get; set; } = true;
    public string DnsServer { get; set; } = "1.1.1.1:53";
}

public enum RoutingState { Stopped, Starting, Running, Stopping }
public readonly record struct TrafficSnapshot(ulong UploadedBytes, ulong DownloadedBytes);
