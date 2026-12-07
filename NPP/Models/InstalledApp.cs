using NPP.Services;

namespace NPP.Models;

public sealed class InstalledApp
{
    public required string Name { get; init; }
    public required string InstallPath { get; init; }
    public string? ExePath { get; init; }
    internal ApplicationLaunchTarget? LaunchTarget { get; set; }
    internal ApplicationIconLocation? IconLocation { get; set; }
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
