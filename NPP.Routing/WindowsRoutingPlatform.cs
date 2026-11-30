using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using NPP.Routing.Interop;
using Serilog;
using WindowsFirewallHelper;
using WindowsFirewallHelper.FirewallRules;

namespace NPP.Routing;

internal static class WindowsRoutingPlatform
{
    private const string DriverName = "netfilter2";

    internal static Task PrepareAsync(string applicationDirectory, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        EnsureDriver(Path.Combine(applicationDirectory, "bin", "nfdriver.sys"));
        RefreshDnsCache();
        EnsureFirewallRules(applicationDirectory);
    }, token);

    private static void EnsureDriver(string bundledDriver)
    {
        if (!File.Exists(bundledDriver)) throw new FileNotFoundException("缺少进程拦截驱动。", bundledDriver);
        var installedDriver = Path.Combine(Environment.SystemDirectory, "drivers", DriverName + ".sys");
        using var service = FindRegisteredDriver();
        var fileExists = File.Exists(installedDriver);
        var bundled = FileVersionInfo.GetVersionInfo(bundledDriver).FileVersion;
        var installed = fileExists ? FileVersionInfo.GetVersionInfo(installedDriver).FileVersion : null;
        if (!NeedsDriverInstall(fileExists, service is not null, bundled, installed)) return;
        if (service is not null)
        {
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            }
            if (!RedirectorApi.UnregisterDriver(DriverName)) throw new InvalidOperationException("无法更新进程拦截驱动。");
        }
        File.Copy(bundledDriver, installedDriver, overwrite: true);
        if (!RedirectorApi.RegisterDriver(DriverName)) throw new InvalidOperationException("无法注册进程拦截驱动，请使用管理员权限运行。");
        Log.Information("Process routing driver installed: {Driver}", installedDriver);
    }

    internal static bool NeedsDriverInstall(bool fileExists, bool serviceRegistered, string? bundled, string? installed)
    {
        if (!fileExists || !serviceRegistered) return true;
        return Version.TryParse(bundled, out var current) && Version.TryParse(installed, out var previous)
            ? current > previous || current.Major != previous.Major
            : !string.Equals(bundled, installed, StringComparison.Ordinal);
    }

    private static ServiceController? FindRegisteredDriver()
    {
        var service = new ServiceController(DriverName);
        try { _ = service.Status; return service; }
        catch (Exception exception) when (exception is Win32Exception { NativeErrorCode: 1060 } or
            InvalidOperationException { InnerException: Win32Exception { NativeErrorCode: 1060 } })
        {
            service.Dispose();
            return null;
        }
        catch { service.Dispose(); throw; }
    }

    private static void EnsureFirewallRules(string applicationDirectory)
    {
        if (!FirewallWAS.IsLocallySupported) return;
        try
        {
            var executables = Directory.EnumerateFiles(applicationDirectory, "*.exe", SearchOption.AllDirectories);
            foreach (var executable in executables)
            {
                if (FirewallManager.Instance.Rules.Any(rule => rule.Name == "NPP" &&
                    string.Equals(rule.ApplicationName, executable, StringComparison.OrdinalIgnoreCase))) continue;
                FirewallManager.Instance.Rules.Add(new FirewallWASRule("NPP", executable, FirewallAction.Allow,
                    FirewallDirection.Inbound, FirewallProfiles.Private | FirewallProfiles.Public | FirewallProfiles.Domain));
            }
        }
        catch (Exception exception) { Log.Warning(exception, "Unable to configure NPP firewall rules"); }
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RefreshDnsCache();
}
