using System.Globalization;
using NPP.Nodes;
using NPP.Routing;

namespace NPP.Configuration;

public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool RunAtStartup { get; set; } = true;
    public bool MinimizeWhenStarted { get; set; }
    public bool ExitWhenClosed { get; set; }
    public bool CheckUpdateWhenOpened { get; set; } = true;
    public bool CheckBetaUpdate { get; set; }
    public string Language { get; set; } = "System";
    public RoutingPreferences Routing { get; set; } = new();
    public NodePreferences Nodes { get; set; } = new();

    public void Normalize()
    {
        Language = string.IsNullOrWhiteSpace(Language) ? "System" : Language;
        if (!Language.Equals("System", StringComparison.OrdinalIgnoreCase))
        {
            try { CultureInfo.GetCultureInfo(Language); }
            catch (CultureNotFoundException) { Language = "System"; }
        }
        Routing ??= new();
        Nodes ??= new();
        Routing.Advanced ??= new();
        Routing.ProxyHost = string.IsNullOrWhiteSpace(Routing.ProxyHost) ? "127.0.0.1" : Routing.ProxyHost.Trim();
        Routing.ProxyPort = string.IsNullOrWhiteSpace(Routing.ProxyPort) ? "10808" : Routing.ProxyPort.Trim();
        Routing.ApplicationDirectories = (Routing.ApplicationDirectories ?? []).Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, paths) in Routing.ProcessGroups ?? [])
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            groups[key] = (groups.GetValueOrDefault(key) ?? []).Concat(paths ?? [])
                .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        Routing.ProcessGroups = groups;
        if (DnsEndpoint.TryNormalize(Routing.Advanced.DnsServer, out var dns)) Routing.Advanced.DnsServer = dns;
        else Routing.Advanced.DnsServer = new RoutingOptions().DnsServer;
    }
}
