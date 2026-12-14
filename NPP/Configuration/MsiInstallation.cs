using System.Runtime.InteropServices;
using System.Text;

namespace NPP.Configuration;

internal static class MsiInstallation
{
    // Stable key component for NPP.exe in scripts/msi/pack.ps1.
    private const string MsiExecutableComponent = "{49AFB576-1689-00EB-302C-136E071A473F}";
    private static readonly Lazy<bool> Registration = new(IsRegisteredMsiExecutable);

    public static bool IsRegistered => Registration.Value;

    private static bool IsRegisteredMsiExecutable()
    {
        var path = new StringBuilder(32768);
        var length = (uint)path.Capacity;
        const int installedLocally = 3;
        return MsiLocateComponentW(MsiExecutableComponent, path, ref length) == installedLocally &&
            string.Equals(path.ToString(), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("msi.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MsiLocateComponentW(string component, StringBuilder path, ref uint length);
}
