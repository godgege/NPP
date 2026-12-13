using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.ApplicationModel;

namespace NPP.Configuration;

internal static class PackageInstallation
{
    public static bool HasIdentity { get; } = HasPackageIdentity();
    // Cache while the app is healthy so crash reporting can use the path without calling WinRT again.
    private static readonly Lazy<string?> LocalState = new(() =>
        HasIdentity ? Windows.Storage.ApplicationData.Current.LocalFolder.Path : null);
    public static string? LocalStateDirectory => LocalState.Value;

    public static string GetLegacyProfileDirectory()
    {
        if (!HasIdentity)
            return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        // A packaged caller's normal known-folder lookup can return its virtualized LocalCache.
        var localAppData = new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091");
        const uint noPackageRedirection = 0x00010000;
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(in localAppData, noPackageRedirection, 0, out var path));
        return path;
    }

    public static string UpdateDescription()
    {
        if (!HasIdentity)
            return "直接运行版可从发布页下载新版本。";
        try
        {
            if (Package.Current.GetAppInstallerInfo()?.Uri is not null)
                return "Windows 应用安装程序会按照安装源的策略检查更新。";
        }
        catch (Exception exception)
        {
            Serilog.Log.Debug(exception, "Could not read the App Installer update source");
            return "可以从发布页查看新版本和安装源。";
        }
        return "当前直接安装了 MSIX。通过发布页的 .appinstaller 安装后，可由 Windows 检查更新。";
    }

    private static bool HasPackageIdentity()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, 0) switch
        {
            122 => true,    // ERROR_INSUFFICIENT_BUFFER
            15700 => false, // APPMODEL_ERROR_NO_PACKAGE
            var error => throw new Win32Exception(error)
        };
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint nameLength, nint name);

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token,
        [MarshalAs(UnmanagedType.LPWStr)] out string path);
}
