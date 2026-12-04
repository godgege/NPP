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
    public bool ExitWhenClosed { get; set; } = true;
    public bool CheckUpdateWhenOpened { get; set; } = true;
    public bool CheckBetaUpdate { get; set; }
    public string Language { get; set; } = "System";
    public RoutingPreferences Routing { get; set; } = new();
    public NodePreferences Nodes { get; set; } = new();

    public bool ShouldExitOnClose(RoutingState routingState) =>
        ExitWhenClosed && routingState == RoutingState.Stopped;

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
        Routing.ProxyHost = Routing.UseLocalhost ? "127.0.0.1"
            : string.IsNullOrWhiteSpace(Routing.ProxyHost) ? "127.0.0.1" : Routing.ProxyHost.Trim();
        Routing.UseLocalhost = false;
        Routing.ProxyPort = string.IsNullOrWhiteSpace(Routing.ProxyPort) ? "10808" : Routing.ProxyPort.Trim();
        Routing.ApplicationDirectories = NormalizeSelectionPaths(Routing.ApplicationDirectories ?? []);
        Routing.SelectedApplicationIdentities = NormalizeApplicationIdentities(Routing.SelectedApplicationIdentities);
        Routing.SelectedApplicationExecutableNames = NormalizeApplicationExecutableNames(Routing.SelectedApplicationExecutableNames);
        var groups = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, paths) in Routing.ProcessGroups ?? [])
        {
            if (string.IsNullOrWhiteSpace(key)) continue;
            groups[key] = NormalizeSelectionPaths((groups.GetValueOrDefault(key) ?? []).Concat(paths ?? []));
        }
        Routing.ProcessGroups = groups;
        Routing.ManualApplicationTargets = NormalizeManualApplicationTargets(Routing.ManualApplicationTargets, groups);
        var launchRules = new Dictionary<string, ApplicationLaunchPreferences>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, rule) in Routing.ApplicationLaunch ?? [])
        {
            if (rule is null) continue;
            var key = NormalizeManualApplicationSource(sourceKey, out var isDirectory);
            var isManual = key is not null;
            if (isManual && !Routing.ManualApplicationTargets.ContainsKey(key!)) continue;
            if (!isManual && sourceKey.StartsWith("app|", StringComparison.OrdinalIgnoreCase) &&
                NormalizeAbsoluteApplicationPath(sourceKey[4..].Trim()) is { } installPath)
                key = "app|" + installPath;
            if (key is null) continue;

            var executable = rule.ExecutablePath is { } path &&
                Path.GetExtension(path.Trim()).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                ? NormalizeAbsoluteApplicationPath(path.Trim()) : null;
            var directory = isManual && !isDirectory && rule.RoutingDirectory is { } scope
                ? NormalizeAbsoluteApplicationPath(scope.Trim()) : null;
            launchRules[key] = rule with { ExecutablePath = executable, RoutingDirectory = directory };
        }
        Routing.ApplicationLaunch = launchRules;
        if (DnsEndpoint.TryNormalize(Routing.Advanced.DnsServer, out var dns)) Routing.Advanced.DnsServer = dns;
        else Routing.Advanced.DnsServer = new RoutingOptions().DnsServer;
    }

    private static List<string> NormalizeSelectionPaths(IEnumerable<string> paths) => paths
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static Dictionary<string, List<string>> NormalizeApplicationIdentities(
        Dictionary<string, List<string>>? savedIdentities)
    {
        var identities = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (installDirectory, identifiers) in savedIdentities ?? [])
        {
            var path = NormalizeAbsoluteApplicationPath(installDirectory.Trim());
            if (path is null) continue;

            var merged = NormalizeSelectionPaths((identities.GetValueOrDefault(path) ?? [])
                .Concat((identifiers ?? []).Select(identifier => identifier?.Trim() ?? string.Empty)));
            if (merged.Count > 0) identities[path] = merged;
        }
        return identities;
    }

    private static Dictionary<string, string> NormalizeApplicationExecutableNames(
        Dictionary<string, string>? savedExecutableNames)
    {
        var executableNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflictingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (installDirectory, executableName) in savedExecutableNames ?? [])
        {
            var path = NormalizeAbsoluteApplicationPath(installDirectory.Trim());
            if (path is null || conflictingPaths.Contains(path) || executableName is null ||
                executableName.Length <= ".exe".Length ||
                !executableName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                executableName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                continue;

            if (executableNames.TryAdd(path, executableName) ||
                executableNames[path].Equals(executableName, StringComparison.OrdinalIgnoreCase))
                continue;

            executableNames.Remove(path);
            conflictingPaths.Add(path);
        }
        return executableNames;
    }

    private static Dictionary<string, List<string>?> NormalizeManualApplicationTargets(
        Dictionary<string, List<string>?>? savedTargets, Dictionary<string, List<string>> groups)
    {
        var targets = new Dictionary<string, List<string>?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, paths) in savedTargets ?? [])
        {
            var key = NormalizeManualApplicationSource(sourceKey, out var isDirectory);
            if (key is null) continue;
            if (!isDirectory || paths is null)
                targets[key] = null;
            else if (!targets.TryGetValue(key, out var existing) || existing is not null)
                targets[key] = NormalizeSelectionPaths((existing ?? []).Concat(paths));
        }

        var knownKeys = targets.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, paths) in groups)
        {
            if (paths.Count == 0) continue;
            var key = NormalizeManualApplicationSource(sourceKey, out var isDirectory);
            if (key is not null && isDirectory && !knownKeys.Contains(key))
                targets[key] = NormalizeSelectionPaths((targets.GetValueOrDefault(key) ?? []).Concat(paths));
        }
        return targets;
    }

    private static string? NormalizeManualApplicationSource(string sourceKey, out bool isDirectory)
    {
        const string DirectoryPrefix = "directory|";
        const string FilePrefix = "file|";
        isDirectory = sourceKey.StartsWith(DirectoryPrefix, StringComparison.OrdinalIgnoreCase);
        if (!isDirectory && !sourceKey.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)) return null;

        var prefix = isDirectory ? DirectoryPrefix : FilePrefix;
        var path = sourceKey[prefix.Length..].Trim();
        // Older directory keys trimmed the separator from drive roots.
        if (isDirectory && path.Length == 2 && path[1] == ':') path += Path.DirectorySeparatorChar;
        if (!isDirectory && !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return null;
        var fullPath = NormalizeAbsoluteApplicationPath(path);
        return fullPath is null ? null : prefix + fullPath;
    }

    private static string? NormalizeAbsoluteApplicationPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
