using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using NPP.Routing;

namespace NPP.SandboxChecks;

internal static partial class Program
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool AppendRules(
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] patterns, nuint count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool RemoveRules([In] nuint[] indexes, nuint count);

    private static async Task CheckLiveRulesAsync(ProcessRouter router, nint redirector, string selected, string unselected,
        IPAddress destination, DirectFixture direct, Action<string, bool, object?> check)
    {
        var directory = Path.GetDirectoryName(selected)!;
        var added = Path.Combine(directory, "新装 [+] Probe.exe");
        var second = Path.Combine(directory, "Second hot probe.exe");
        File.Copy(Environment.ProcessPath!, added, overwrite: true);
        File.Copy(Environment.ProcessPath!, second, overwrite: true);
        using var selectedProcess = OpenLiveWorker(selected, destination, direct.TcpPort);
        using var addedProcess = OpenLiveWorker(added, destination, direct.TcpPort);
        var before = await Task.WhenAll(ExchangeAsync(selectedProcess, "first"), ExchangeAsync(addedProcess, "first"));
        check("persistent selected and unselected TCP sockets begin on their respective paths",
            before.SequenceEqual(["PROXIED", "DIRECT"]), before);

        var append = Marshal.GetDelegateForFunctionPointer<AppendRules>(NativeLibrary.GetExport(redirector, "aio_appendRules"));
        var failedBatch = append([ProcessPathRules.ForExecutable(unselected), "["], 2);
        var afterFailure = await RunWorkerAsync(unselected, "probe", "tcp", destination.ToString(), direct.TcpPort.ToString(), "32", "normal");
        check("native rule batch with an invalid second rule publishes nothing",
            !failedBatch && afterFailure.Success && afterFailure.Prefix == "DIRECT" && router.ReadRuleDownloads().Count == 1,
            afterFailure);

        var oldTotals = router.ReadRuleDownloads().Single();
        var during = Task.WhenAll(ExchangeAsync(selectedProcess, "during"), ExchangeAsync(addedProcess, "during"));
        await Task.WhenAll(router.AddExecutablePathsAsync([selected, added, second]),
            router.AddExecutablePathsAsync([added]), during);
        var after = await Task.WhenAll(ExchangeAsync(selectedProcess, "after"), ExchangeAsync(addedProcess, "after"));
        check("open proxied and open direct TCP sockets both keep working across live updates",
            (await during).SequenceEqual(["PROXIED", "DIRECT"]) && after.SequenceEqual(["PROXIED", "DIRECT"]),
            new { During = await during, After = after });
        var nextConnection = await ExchangeAsync(addedProcess, "new");
        check("a process that was already running takes the new rule on its next TCP connection",
            nextConnection == "PROXIED", nextConnection);

        var udp = await RunWorkerAsync(second, "probe", "udp", destination.ToString(), direct.UdpPort.ToString(), "64", "normal");
        var excluded = await RunWorkerAsync(unselected, "probe", "tcp", destination.ToString(), direct.TcpPort.ToString(), "32", "normal");
        check("second new executable uses SOCKS5 over UDP while an unselected process stays direct",
            udp.Success && udp.Prefix == "PROXIED" && excluded.Success && excluded.Prefix == "DIRECT", new { udp, excluded });
        var totals = router.ReadRuleDownloads();
        check("hot additions preserve the original rule counter and attribute new connections by their exact paths",
            totals.Count == 3 && totals[0].ExecutablePath == selected && totals[0].Bytes > oldTotals.Bytes &&
            totals[1].ExecutablePath == added && totals[1].Bytes > 0 &&
            totals[2].ExecutablePath == second && totals[2].Bytes > 0, totals);

        var remove = Marshal.GetDelegateForFunctionPointer<RemoveRules>(NativeLibrary.GetExport(redirector, "aio_removeRules"));
        var rejectedRemoval = !remove([0, 99], 2);
        var afterRejection = await ExchangeAsync(selectedProcess, "new");
        check("a batch with an invalid removal index leaves every rule in force",
            rejectedRemoval && router.ReadRuleDownloads().Count == 3 && afterRejection == "PROXIED", afterRejection);

        await router.RemoveExecutablePathsAsync([selected, second]);
        var afterRemoval = await Task.WhenAll(ExchangeAsync(selectedProcess, "after removal"), ExchangeAsync(addedProcess, "new"));
        var directAfterRemoval = await ExchangeAsync(selectedProcess, "new");
        var udpAfterRemoval = await RunWorkerAsync(second, "probe", "udp", destination.ToString(), direct.UdpPort.ToString(), "64", "normal");
        check("hot removal preserves open TCP connections, releases new TCP and UDP, and keeps retained rules active",
            afterRemoval.SequenceEqual(["PROXIED", "PROXIED"]) && directAfterRemoval == "DIRECT" &&
            udpAfterRemoval.Success && udpAfterRemoval.Prefix == "DIRECT",
            new { afterRemoval, directAfterRemoval, udpAfterRemoval });
        var retainedTotals = router.ReadRuleDownloads();
        check("removal keeps the surviving executable's downloads and updates the ordered path mapping",
            retainedTotals.Count == 1 && retainedTotals[0].ExecutablePath == added && totals.Count == 3 &&
            retainedTotals[0].Bytes >= totals[1].Bytes, retainedTotals);

        await router.RemoveExecutablePathsAsync([added]);
        var emptyRules = await ExchangeAsync(addedProcess, "new");
        check("removing all rules keeps the session active with new traffic direct",
            !router.IsStopped && router.ReadRuleDownloads().Count == 0 && emptyRules == "DIRECT", emptyRules);
        await router.AddExecutablePathsAsync([selected]);
        var readded = await ExchangeAsync(selectedProcess, "new");
        check("rules can be added again in a live session after removing the last rule", readded == "PROXIED", readded);
        await ExchangeAsync(selectedProcess, "quit");
        await ExchangeAsync(addedProcess, "quit");
    }

    private static Process OpenLiveWorker(string executable, IPAddress destination, int port)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        };
        foreach (var argument in new[] { "live-worker", destination.ToString(), port.ToString() })
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Unable to start live rule worker.");
    }

    private static async Task<string?> ExchangeAsync(Process process, string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        await process.StandardInput.WriteLineAsync(command.AsMemory(), timeout.Token);
        return await process.StandardOutput.ReadLineAsync(timeout.Token);
    }

    private static async Task<int> LiveWorkerAsync(string[] args)
    {
        using var client = new TcpClient();
        var address = IPAddress.Parse(args[0]);
        var port = int.Parse(args[1]);
        while (await Console.In.ReadLineAsync() is { } command && command != "quit")
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            if (command == "new")
            {
                var probe = await ProbeAsync(["tcp", args[0], args[1], "1024", "normal"]);
                Console.WriteLine(probe.Success ? probe.Prefix : probe.Error);
                continue;
            }

            if (command == "first") await client.ConnectAsync(address, port, timeout.Token);
            var stream = client.GetStream();
            var message = "keep|" + command + "|" + new string('x', 8192);
            await Wire.WriteMessageAsync(stream, message, timeout.Token);
            var reply = await Wire.ReadMessageAsync(stream, timeout.Token);
            var prefix = reply.Split('|', 2)[0];
            Console.WriteLine(reply == prefix + "|" + message ? prefix : "Corrupted fixture response.");
        }
        return 0;
    }
}
