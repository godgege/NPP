using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Serilog;

namespace NPP.Routing;

internal static class WindowsRoutingPlatform
{
    internal const string DriverName = "NppRoutingFilter";

    internal static Task PrepareAsync(string applicationDirectory, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var driver = Path.Combine(applicationDirectory, "bin", "nfdriver.sys");
        if (!File.Exists(driver)) throw new FileNotFoundException("缺少进程拦截驱动。", driver);
        RefreshDnsCache();
    }, token);

    internal static DriverLease OpenDriver(string applicationDirectory)
    {
        var nonce = Guid.NewGuid().ToString("N");
        var pipe = new NamedPipeServerStream("NPP.DriverHost." + nonce, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var helper = Path.GetFullPath(Path.Combine(applicationDirectory, "NPP.DriverHost.exe"));
            var processId = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            var service = GetPackageServiceName();
            using var process = service is null ? StartDevelopmentHost(helper, processId, nonce) : null;
            if (service is not null) StartPackagedHost(service, helper, processId, nonce);
            pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            ReadStatusAsync(pipe, timeout.Token).GetAwaiter().GetResult();
            return new DriverLease(pipe);
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    internal sealed class DriverLease(NamedPipeServerStream pipe) : IDisposable
    {
        public Task Cleanup { get; private set; } = Task.CompletedTask;

        public void Dispose()
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                pipe.WriteByte(1);
                ReadStatusAsync(pipe, timeout.Token).GetAwaiter().GetResult();
                Cleanup = ObserveCleanupAsync();
            }
            catch { pipe.Dispose(); throw; }
        }

        private async Task ObserveCleanupAsync()
        {
            using (pipe)
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
            {
                try { await ReadStatusAsync(pipe, timeout.Token).ConfigureAwait(false); }
                catch (Exception error) { Log.Error(error, "Failed to finish unloading the NPP session driver"); }
            }
        }
    }

    private static async Task ReadStatusAsync(Stream pipe, CancellationToken token)
    {
        var bytes = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(bytes.AsMemory(), token).ConfigureAwait(false);
        var error = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        if (error != 0) throw new Win32Exception(error);
    }

    private static Process StartDevelopmentHost(string helper, string processId, string nonce)
    {
        var info = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(processId);
        info.ArgumentList.Add(nonce);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动分流驱动保护进程。");
    }

    private static string? GetPackageServiceName()
    {
        uint length = 256;
        var family = new StringBuilder((int)length);
        var error = GetCurrentPackageFamilyName(ref length, family);
        if (error == 15700) return null; // APPMODEL_ERROR_NO_PACKAGE
        if (error != 0) throw new Win32Exception(error);
        var name = family.ToString().Split('_', 2)[0];
        return name switch
        {
            "NPP.Desktop" => "NppRoutingDriverHost",
            "NPP.Desktop.Dev" => "NppRoutingDriverHostDev",
            _ => throw new InvalidOperationException("无法识别此安装包的分流驱动服务。")
        };
    }

    private static void StartPackagedHost(string name, string executable, string processId, string nonce)
    {
        using var manager = OpenSCManager(null, null, 1); // SC_MANAGER_CONNECT
        if (manager.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        using var service = OpenService(manager, name, 0x15); // START | QUERY_CONFIG | QUERY_STATUS
        if (service.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        QueryServiceConfig(service, 0, 0, out var bytes);
        if (bytes == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (!QueryServiceConfig(service, buffer, bytes, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            var config = Marshal.PtrToStructure<ServiceConfig>(buffer);
            var image = Marshal.PtrToStringUni(config.BinaryPath)?.Trim('"');
            if (image is null || !string.Equals(Environment.ExpandEnvironmentVariables(image), executable, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("驱动守护服务不属于当前安装包。");
        }
        finally { Marshal.FreeHGlobal(buffer); }
        var timer = Stopwatch.StartNew();
        while (!StartService(service, 2, [processId, nonce]))
        {
            var error = Marshal.GetLastWin32Error();
            if (error is not (1056 or 1061) || timer.Elapsed >= TimeSpan.FromSeconds(15) ||
                !QueryServiceStatus(service, out var status) || status.State is not (1 or 3)) // STOPPED or STOP_PENDING
                throw new Win32Exception(error);
            Thread.Sleep(100);
        }
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private ServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceConfig
    {
        public uint Type, Start, ErrorControl;
        public nint BinaryPath;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint Type, State, Accepted, Win32Exit, ServiceExit, Checkpoint, WaitHint;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder name);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ServiceHandle OpenService(ServiceHandle manager, string name, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryServiceConfig(ServiceHandle service, nint config, uint bytes, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(ServiceHandle service, out ServiceStatus status);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartService(ServiceHandle service, int count,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] arguments);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);
    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool RefreshDnsCache();
}
