using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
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
            using var process = StartDriverHost(helper, processId, nonce);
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

    private static Process StartDriverHost(string helper, string processId, string nonce)
    {
        var info = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(processId);
        info.ArgumentList.Add(nonce);
        return Process.Start(info) ?? throw new InvalidOperationException("无法启动分流驱动保护进程。");
    }

    [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern bool RefreshDnsCache();
}
