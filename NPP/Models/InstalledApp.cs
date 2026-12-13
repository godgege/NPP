namespace NPP.Models;

internal sealed record ApplicationLaunchTarget(
    string ExecutablePath,
    string? AppUserModelId = null,
    string? ShortcutPath = null);

internal readonly record struct ApplicationIconLocation(string Path, int Index);

public sealed class InstalledApp
{
    public required string Name { get; init; }
    public required string InstallPath { get; init; }
    public string? ExePath { get; set; }
    public bool HasDedicatedDirectory { get; set; }
    internal bool HasConflictingEntries { get; set; }
    internal ApplicationLaunchTarget? LaunchTarget { get; set; }
    internal ApplicationIconLocation? IconLocation { get; set; }
    internal string? PackageLogoResource { get; set; }
    public HashSet<string> IdentityKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool IsSelected { get; set; }

    public string Initial
    {
        get
        {
            var trimmed = Name.Trim();
            if (string.IsNullOrEmpty(trimmed))
                return "?";
            if (trimmed.StartsWith("Antigravity IDE", StringComparison.OrdinalIgnoreCase))
                return "AI";
            if (trimmed.StartsWith("Antigravity", StringComparison.OrdinalIgnoreCase))
                return "AG";
            return trimmed[..1].ToUpperInvariant();
        }
    }
}
