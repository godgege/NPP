using System.Text.Json.Serialization;

namespace NPP.Routing;

public sealed class RoutingPreferences
{
    public bool AutoStart { get; set; } = true;
    public string ProxyHost { get; set; } = "127.0.0.1";
    public string ProxyPort { get; set; } = "10808";
    // Read the former address override when migrating existing profiles.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UseLocalhost { get; set; }
    public RoutingOptions Advanced { get; set; } = new();
    public List<string> ApplicationDirectories { get; set; } = [];
    public Dictionary<string, List<string>> SelectedApplicationIdentities { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SelectedApplicationExecutableNames { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, List<string>> ProcessGroups { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    // Null targets use the source path directly. Legacy directory targets retain their fixed executable list.
    public Dictionary<string, List<string>?> ManualApplicationTargets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ApplicationLaunchPreferences> ApplicationLaunch { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ApplicationLaunchPreferences
{
    public bool AutoStart { get; init; }
    public string? ExecutablePath { get; init; }
    public string? RoutingDirectory { get; init; }
}

public sealed record RoutingOptions
{
    public bool EnableUdp { get; set; } = true;
    public bool IncludeChildProcesses { get; set; } = true;
    public bool BypassLan { get; set; } = true;
    public string DnsServer { get; set; } = "1.1.1.1:53";
}

public enum RoutingState { Stopped, Starting, Running, Stopping }
public readonly record struct TrafficSnapshot(ulong UploadedBytes, ulong DownloadedBytes);
public readonly record struct RuleDownload(string ExecutablePath, ulong Bytes);
