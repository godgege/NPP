using System.Globalization;
using NPP.Nodes;
using NPP.Routing;

namespace NPP.Configuration;

public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;
    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public int DataVersion { get; set; }
    public bool RunAtStartup { get; set; } = true;
    public bool MinimizeWhenStarted { get; set; }
    public bool ExitWhenClosed { get; set; } = true;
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
        Routing.ProxyHost = string.IsNullOrWhiteSpace(Routing.ProxyHost) ? "127.0.0.1" : Routing.ProxyHost.Trim();
        Routing.ProxyPort = string.IsNullOrWhiteSpace(Routing.ProxyPort) ? "10808" : Routing.ProxyPort.Trim();
        Routing.ApplicationDirectories = NormalizeSelectionPaths(Routing.ApplicationDirectories ?? []);
        Routing.SelectedApplicationIdentities = NormalizeApplicationIdentities(Routing.SelectedApplicationIdentities);
        Routing.SelectedApplicationExecutableNames = NormalizeApplicationExecutableNames(Routing.SelectedApplicationExecutableNames);
        Routing.ManualApplicationTargets = NormalizeManualApplicationTargets(Routing.ManualApplicationTargets);
        var rules = new Dictionary<string, ApplicationRoutingRule>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, rule) in Routing.ApplicationRules ?? [])
        {
            if (rule is null) continue;
            var key = NormalizeRuleSource(source);
            if (key is null) continue;
            var directories = NormalizeRulePaths(rule.Directories);
            var files = NormalizeRulePaths(rule.Executables)
                .Where(path => path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
            if (directories.Count > 0 || files.Count > 0)
                rules[key] = new ApplicationRoutingRule { Directories = directories, Executables = files };
        }
        Routing.ApplicationRules = rules;
        var launchRules = new Dictionary<string, ApplicationLaunchPreferences>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, rule) in Routing.ApplicationLaunch ?? [])
        {
            if (rule is null) continue;
            var key = NormalizeRuleSource(sourceKey);
            if (key is null) continue;
            var isManual = !key.StartsWith("app|", StringComparison.OrdinalIgnoreCase);
            if (isManual && !Routing.ManualApplicationTargets.ContainsKey(key)) continue;

            var executable = rule.ExecutablePath is { } path &&
                Path.GetExtension(path.Trim()).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                ? NormalizeAbsoluteApplicationPath(path.Trim()) : null;
            var directory = key.StartsWith("file|", StringComparison.OrdinalIgnoreCase) && rule.RoutingDirectory is { } scope
                ? NormalizeAbsoluteApplicationPath(scope.Trim()) : null;
            launchRules[key] = rule with { ExecutablePath = executable, RoutingDirectory = directory };
        }
        Routing.ApplicationLaunch = launchRules;
        if (DnsEndpoint.TryNormalize(Routing.Advanced.DnsServer, out var dns)) Routing.Advanced.DnsServer = dns;
        else Routing.Advanced.DnsServer = new RoutingOptions().DnsServer;
    }

    private static List<string> NormalizeSelectionPaths(IEnumerable<string> paths) => paths
        .Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static List<string> NormalizeRulePaths(List<string>? paths) =>
        NormalizeSelectionPaths(paths ?? []).Select(path => NormalizeAbsoluteApplicationPath(path.Trim()))
            .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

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
        Dictionary<string, List<string>?>? savedTargets)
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

        return targets;
    }

    internal static string? NormalizeRuleSource(string sourceKey)
    {
        if (!sourceKey.StartsWith("app|", StringComparison.OrdinalIgnoreCase))
            return NormalizeManualApplicationSource(sourceKey, out _);
        var root = NormalizeAbsoluteApplicationPath(sourceKey[4..].Trim());
        return root == null ? null : "app|" + root;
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
