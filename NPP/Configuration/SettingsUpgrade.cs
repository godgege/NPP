using System.Text.Json;

namespace NPP.Configuration;

// A one-time JSON import, not a second configuration model or runtime mode.
internal static class SettingsUpgrade
{
    internal static bool TryProperty(JsonElement value, string name, out JsonElement result)
    {
        foreach (var property in value.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { result = property.Value; return true; }
        result = default;
        return false;
    }

    internal static void MergeLegacyClosePreferences(JsonElement root, AppSettings settings)
    {
        if (TryProperty(root, "exitWhenRoutingStopped", out var stopped) &&
            stopped.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings.ExitWhenClosed = Boolean(root, "exitWhenClosed", false) || stopped.GetBoolean();
    }

    internal static AppSettings Import(JsonElement root)
    {
        var settings = new AppSettings
        {
            RunAtStartup = Boolean(root, "RunAtStartup", true),
            MinimizeWhenStarted = Boolean(root, "MinimizeWhenStarted", false),
            ExitWhenClosed = Boolean(root, "ExitWhenClosed", true),
            CheckUpdateWhenOpened = Boolean(root, "CheckUpdateWhenOpened", true),
            CheckBetaUpdate = Boolean(root, "CheckBetaUpdate", false),
            Language = Text(root, "Language", "System")
        };
        settings.Routing.AutoStart = Boolean(root, "StartWhenOpened", true);
        settings.Routing.ProxyHost = Text(root, "LiteProxyHost", "127.0.0.1");
        settings.Routing.ProxyPort = Text(root, "LiteProxyPort", "10808");
        settings.Routing.UseLocalhost = Boolean(root, "UseLocalhostOverride", true);
        if (TryProperty(root, "Redirector", out var options) && options.ValueKind == JsonValueKind.Object)
        {
            settings.Routing.Advanced.EnableUdp = Boolean(options, "FilterUDP", true);
            settings.Routing.Advanced.IncludeChildProcesses = Boolean(options, "FilterParent", false);
            settings.Routing.Advanced.BypassLan = Boolean(options, "BypassLan", true);
            settings.Routing.Advanced.DnsServer = Text(options, "DNSHost", "1.1.1.1:53");
        }
        if (TryProperty(root, "SelectedAppPaths", out var directories) && directories.ValueKind == JsonValueKind.Array)
            settings.Routing.ApplicationDirectories = Strings(directories);
        if (TryProperty(root, "LiteProcessGroups", out var groups) && groups.ValueKind == JsonValueKind.Object)
            foreach (var property in groups.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.Array) continue;
                var key = property.Name.StartsWith("app|", StringComparison.OrdinalIgnoreCase) ||
                          property.Name.StartsWith("directory|", StringComparison.OrdinalIgnoreCase)
                    ? property.Name : "app|" + property.Name;
                settings.Routing.ProcessGroups[key] = (settings.Routing.ProcessGroups.GetValueOrDefault(key) ?? [])
                    .Concat(Strings(property.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
        settings.Normalize();
        return settings;
    }

    private static List<string> Strings(JsonElement array) => array.EnumerateArray()
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToList();
    private static bool Boolean(JsonElement root, string key, bool fallback) => TryProperty(root, key, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static string Text(JsonElement root, string key, string fallback) => TryProperty(root, key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
}
