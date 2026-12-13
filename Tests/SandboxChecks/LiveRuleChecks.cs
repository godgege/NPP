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

    private static async Task CheckDirectoryRulesAsync(ProcessRouter router, string workers, string selected,
        IPAddress address, DirectFixture direct, Action<string, bool, object?> check)
    {
        string CopyWorker(string subdirectory)
        {
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(workers, subdirectory)).FullName, "Helper.exe");
            File.Copy(Environment.ProcessPath!, path, true);
            return path;
        }
        Task<ProbeResult> Probe(string exe, string protocol = "tcp") => RunWorkerAsync(exe, "probe", protocol,
            address.ToString(), (protocol == "tcp" ? direct.TcpPort : direct.UdpPort).ToString(), "128", "normal");

        var root = ProcessPathRules.DirectoryKey(Path.Combine(workers, "APP [+]"));
        var helpers = ProcessPathRules.DirectoryKey(Path.Combine(workers, "AppData", "private"));
        var other = CopyWorker("Other");
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [selected] = "original", [root] = "product", [helpers] = "product", [other] = "manual"
        };
        await router.ReplaceRulesAsync(rules);
        var updated = CopyWorker(Path.Combine("App [+]", "new-build", "bin"));
        var independent = CopyWorker(Path.Combine("AppData", "private", "bin"));
        var adjacent = CopyWorker("App [+]-other");
        var outside = CopyWorker(Path.Combine("Other", "bin"));
        var first = await Probe(updated);
        var independentUdp = await Probe(independent, "udp");
        var excluded = await Task.WhenAll(Probe(adjacent), Probe(outside));
        var manual = await Probe(other);
        check("new subdirectories hit on the first connection and standalone helpers use their own directory",
            first.Prefix == "PROXIED" && independentUdp.Prefix == "PROXIED" &&
            excluded.All(result => result.Prefix == "DIRECT") && manual.Prefix == "PROXIED",
            new { first, independentUdp, excluded, manual });
        var nested = ProcessPathRules.DirectoryKey(Path.GetDirectoryName(updated)!);
        rules[nested] = "nested";
        rules[updated] = "exact";
        await router.ReplaceRulesAsync(rules);
        ulong Bytes(string key) => router.ReadRuleDownloads().Single(rule => rule.ExecutablePath == key).Bytes;
        var original = Bytes(root);
        await Probe(updated);
        check("exact rule takes precedence without charging either directory",
            Bytes(updated) > 0 && Bytes(nested) == 0 && Bytes(root) == original, router.ReadRuleDownloads());
        rules.Remove(updated);
        await router.ReplaceRulesAsync(rules);
        await Probe(updated);
        check("removing the exact path falls back to the most specific directory",
            Bytes(nested) > 0 && Bytes(root) == original, router.ReadRuleDownloads());
        await router.ReplaceRulesAsync(new Dictionary<string, string> { [selected] = "original" });
        check("removing directory scopes releases subsequent connections", (await Probe(updated)).Prefix == "DIRECT", updated);
    }

    private static Process StartHelperParent(string selected, IPAddress address, int port, string name)
    {
        var marker = Path.Combine(Path.GetDirectoryName(selected)!, name);
        var info = new ProcessStartInfo(selected) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "launch-helper", marker, address.ToString(), port.ToString() })
            info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Unable to launch helper parent");
    }

    private static async Task WaitForMarkerAsync(string path)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!File.Exists(path)) await Task.Delay(40, timeout.Token);
    }

    private static async Task<int> LaunchHelperAsync(string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "ChildProbe.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add("detached-helper");
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var child = Process.Start(info) ?? throw new IOException("Unable to launch helper");
        await WaitForMarkerAsync(args[0] + ".exit");
        return 0;
    }

    private static async Task<int> DetachedHelperAsync(string[] args)
    {
        File.WriteAllText(args[0] + ".ready", Environment.ProcessId.ToString());
        await WaitForMarkerAsync(args[0] + ".connect");
        var result = await ProbeAsync(["tcp", args[1], args[2], "128", "normal"]);
        await File.WriteAllTextAsync(args[0] + ".tmp", JsonSerializer.Serialize(result));
        File.Move(args[0] + ".tmp", args[0] + ".result");
        return 0;
    }

    private static async Task CheckDetachedHelperAsync(Process parent, string workers, string name,
        Action<string, bool, object?> check)
    {
        var marker = Path.Combine(workers, name);
        File.WriteAllText(marker + ".exit", "");
        await parent.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        // Wait past the ETW buffer flush interval. No live parent is available for the connection.
        await Task.Delay(500);
        File.WriteAllText(marker + ".connect", "");
        await WaitForMarkerAsync(marker + ".result");
        var result = JsonSerializer.Deserialize<ProbeResult>(await File.ReadAllTextAsync(marker + ".result"));
        check($"{name} child keeps its inherited rule after the selected parent exits",
            result is { Success: true, Prefix: "PROXIED" }, result);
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
