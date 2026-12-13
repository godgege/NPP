using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using NPP.Routing;
using NPP.Routing.Connectivity;

namespace NPP.SandboxChecks;

internal sealed record ProbeResult(bool Success, string Prefix, int Bytes, string? Error = null, string? ErrorKind = null);
internal sealed record CheckResult(string Name, bool Passed, object? Evidence = null);

internal static partial class Program
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static async Task<int> Main(string[] args)
    {
        var containerType = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control", "ContainerType", 0);
        if (!Equals(containerType, 4) ||
            (!Environment.UserName.Equals("WDAGUtilityAccount", StringComparison.OrdinalIgnoreCase) &&
             !System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem))
        {
            Console.Error.WriteLine("Refusing to load a routing driver outside Windows Sandbox.");
            return 90;
        }
        if (args.Length == 0) return 91;
        if (args[0] == "probe")
        {
            Console.WriteLine(JsonSerializer.Serialize(await ProbeAsync(args[1..])));
            return 0;
        }
        if (args[0] == "live-worker")
            return await LiveWorkerAsync(args[1..]);
        if (args[0] == "launch-helper")
            return await LaunchHelperAsync(args[1..]);
        if (args[0] == "detached-helper")
            return await DetachedHelperAsync(args[1..]);
        if (args[0] == "chain")
        {
            var depth = int.Parse(args[1]);
            var executable = Path.Combine(AppContext.BaseDirectory, depth == 1 ? "ChildProbe.exe" : "MiddleProbe.exe");
            string[] childArgs = depth == 1 ? ["probe", .. args[2..]]
                : ["chain", (depth - 1).ToString(), .. args[2..]];
            Console.WriteLine(JsonSerializer.Serialize(await RunWorkerAsync(executable, childArgs)));
            return 0;
        }
        if (args[0] == "serve" && args.Length == 2)
            return await ServeAsync(Path.GetFullPath(args[1]));
        if (args[0] == "proxy-only" && args.Length == 2)
            return await ServeProxyOnlyAsync(Path.GetFullPath(args[1]));
        if (args[0] == "ipv6" && args.Length == 3)
            return await AuditIpv6Async(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
        if (args[0] is "driver-session" or "driver-before-attach" && args.Length == 3)
        {
            var directory = Path.GetFullPath(args[1]);
            NativeLibrary.Load(Path.Combine(directory, "nfapi.dll"));
            NativeLibrary.SetDllImportResolver(typeof(NativeProcessRedirector).Assembly,
                (name, _, _) => name == "Redirector.bin" ? NativeLibrary.Load(Path.Combine(directory, name)) : 0);
            try
            {
                using var preparing = args[0] == "driver-before-attach" ? WindowsRoutingPlatform.OpenDriver(directory) : null;
                var router = new ProcessRouter(new NativeProcessRedirector(directory));
                if (preparing is null)
                    await router.StartAsync(new RoutingRequest(new ProxyEndpoint("127.0.0.1", 10808),
                        [Environment.ProcessPath!], new RoutingOptions()));
                File.WriteAllText(args[2], Environment.ProcessId.ToString());
                await Task.Delay(Timeout.Infinite);
            }
            catch (Exception exception)
            {
                File.WriteAllText(args[2] + ".error", exception.ToString());
                return 1;
            }
        }
        if (args[0] != "audit" || args.Length != 3) return 92;
        return await AuditAsync(Path.GetFullPath(args[1]), Path.GetFullPath(args[2]));
    }

    private static async Task<ProbeResult> ProbeAsync(string[] args)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var address = IPAddress.Parse(args[1]);
            var endpoint = new IPEndPoint(address, int.Parse(args[2]));
            if (args[0] is "http" or "tls")
                return await ProbeObservationAsync(endpoint, args[0] == "tls", timeout.Token);
            var payload = (args[4] == "half" ? "half|" : "message|") + new string('x', int.Parse(args[3]));
            if (args[0] == "tcp")
            {
                using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                if (address.IsIPv4MappedToIPv6) socket.DualMode = true;
                await socket.ConnectAsync(endpoint, timeout.Token);
                using var stream = new NetworkStream(socket, ownsSocket: false);
                await Wire.WriteMessageAsync(stream, payload, timeout.Token);
                if (args[4] == "half") socket.Shutdown(SocketShutdown.Send);
                var response = await Wire.ReadMessageAsync(stream, timeout.Token);
                var prefix = response.Split('|', 2)[0];
                return new(response == prefix + "|" + payload && prefix is "DIRECT" or "PROXIED", prefix, response.Length);
            }
            using var udp = new UdpClient(address.AddressFamily);
            if (address.IsIPv4MappedToIPv6) udp.Client.DualMode = true;
            var sendTo = args[0].EndsWith("-sendto", StringComparison.Ordinal);
            var dns = args[0].StartsWith("dns", StringComparison.Ordinal);
            if (!sendTo) udp.Connect(endpoint);
            var packet = dns
                ? new byte[] { 0x6e, 0x70, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 3, 110, 112, 112, 4, 116, 101, 115, 116, 0, 0, 1, 0, 1 }
                : Encoding.UTF8.GetBytes(payload);
            if (sendTo) await udp.SendAsync(packet, endpoint, timeout.Token);
            else await udp.SendAsync(packet, timeout.Token);
            var reply = await udp.ReceiveAsync(timeout.Token);
            if (dns)
                return new(reply.Buffer.Length > packet.Length && reply.Buffer[0] == 0x6e && reply.Buffer[1] == 0x70,
                    new IPAddress(reply.Buffer[^4..]).ToString(), reply.Buffer.Length);
            var text = Encoding.UTF8.GetString(reply.Buffer);
            var udpPrefix = text.Split('|', 2)[0];
            return new(text == udpPrefix + "|" + payload && udpPrefix is "DIRECT" or "PROXIED", udpPrefix, reply.Buffer.Length);
        }
        catch (Exception exception)
        {
            var cause = exception.GetBaseException();
            return new(false, "", 0, cause.Message, (cause as SocketException)?.SocketErrorCode.ToString());
        }
    }

    private static async Task<ProbeResult> ProbeObservationAsync(IPEndPoint endpoint, bool useTls, CancellationToken token)
    {
        using var socket = new TcpClient(endpoint.AddressFamily);
        await socket.ConnectAsync(endpoint.Address, endpoint.Port, token);
        var transport = socket.GetStream();
        var host = useTls ? "traffic-tls.example.test" : "traffic-http.example.test";
        using var tls = useTls ? new SslStream(transport, leaveInnerStreamOpen: true,
            userCertificateValidationCallback: (_, _, _, _) => true) : null;
        if (tls is not null)
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, token);
        Stream stream = tls is null ? transport : tls;
        await stream.WriteAsync("GET /fixture-private-token HTTP/1.1\r\nHo"u8.ToArray(), token);
        await Task.Delay(40, token);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"st: {host}\r\nConnection: close\r\n\r\n"), token);
        using var response = new MemoryStream();
        await stream.CopyToAsync(response, token);
        var bytes = response.ToArray();
        var success = bytes.Length >= SocksFixture.ObservationResponseBytes && bytes.AsSpan().StartsWith("HTTP/1.1 200 OK"u8);
        return new(success, success ? "PROXIED" : "", bytes.Length);
    }

    private static async Task<ProbeResult> RunWorkerAsync(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new IOException("Unable to start fixture worker.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(12));
            var text = await output;
            return JsonSerializer.Deserialize<ProbeResult>(text)
                ?? new(false, "", 0, "Worker returned no JSON: " + await error);
        }
        catch (Exception exception)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            return new(false, "", 0, exception.Message + "; " + await error);
        }
    }

    private static async Task<string> NetworkSnapshotAsync()
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings");
        var proxy = new[] { "ProxyEnable", "ProxyServer", "AutoConfigURL", "AutoDetect" }
            .ToDictionary(name => name, name => key?.GetValue(name));
        var adapters = NetworkInterface.GetAllNetworkInterfaces().OrderBy(adapter => adapter.Id).Select(adapter => new
        {
            adapter.Id,
            Addresses = adapter.GetIPProperties().UnicastAddresses.Select(address => address.Address.ToString()).Order().ToArray(),
            Dns = adapter.GetIPProperties().DnsAddresses.Select(address => address.ToString()).Order().ToArray(),
            Gateways = adapter.GetIPProperties().GatewayAddresses.Select(address => address.Address.ToString()).Order().ToArray()
        }).ToArray();
        return JsonSerializer.Serialize(new
        {
            Proxy = proxy, Adapters = adapters,
            WinHttp = await ReadCommandAsync("netsh.exe", "winhttp", "show", "proxy"),
            Routes = await ReadCommandAsync("route.exe", "print", "-4")
        });
    }

    private static async Task<int> ServeAsync(string results)
    {
        Directory.CreateDirectory(results);
        await using var direct = new DirectFixture();
        await using var socks = new SocksFixture();
        var address = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(entry => entry.Address).First(entry => entry.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(entry));
        File.WriteAllText(Path.Combine(results, "ready.json"), JsonSerializer.Serialize(new
        {
            ProcessId = Environment.ProcessId, Address = address.ToString(), SocksPort = socks.Port,
            direct.TcpPort, direct.UdpPort
        }, Json));
        while (!File.Exists(Path.Combine(results, "stop")))
        {
            File.WriteAllText(Path.Combine(results, "observations.json"), JsonSerializer.Serialize(socks.Observations.ToArray(), Json));
            await Task.Delay(250);
        }
        return 0;
    }

    private static async Task<int> ServeProxyOnlyAsync(string results)
    {
        Directory.CreateDirectory(results);
        await using var socks = new SocksFixture();
        File.WriteAllText(Path.Combine(results, "ready.json"), JsonSerializer.Serialize(new
        {
            ProcessId = Environment.ProcessId, Address = "203.0.113.17", SocksPort = socks.Port,
            TcpPort = 443, UdpPort = 443, Mode = "loopback proxy only"
        }, Json));
        while (!File.Exists(Path.Combine(results, "stop")))
        {
            File.WriteAllText(Path.Combine(results, "observations.json"), JsonSerializer.Serialize(socks.Observations.ToArray(), Json));
            await Task.Delay(250);
        }
        return 0;
    }

    private static async Task<int> AuditIpv6Async(string applicationDirectory, string results)
    {
        Directory.CreateDirectory(results);
        var checks = new List<CheckResult>();
        NativeLibrary.Load(Path.Combine(applicationDirectory, "nfapi.dll"));
        NativeLibrary.SetDllImportResolver(typeof(NativeProcessRedirector).Assembly,
            (name, _, _) => name == "Redirector.bin" ? NativeLibrary.Load(Path.Combine(applicationDirectory, name)) : 0);
        var executable = Path.Combine(results, "SelectedProbe.exe");
        File.Copy(Environment.ProcessPath!, executable, overwrite: true);
        await using var socks = new SocksFixture();
        var router = new ProcessRouter(new NativeProcessRedirector(applicationDirectory));
        try
        {
            await router.StartAsync(new RoutingRequest(new ProxyEndpoint("127.0.0.1", (ushort)socks.Port), [executable],
                new RoutingOptions { BypassLan = false, IncludeChildProcesses = false, DnsServer = "9.9.9.9:53" }));
            foreach (var mode in new[] { "udp", "udp-sendto", "dns-sendto" })
            {
                var result = await RunWorkerAsync(executable, "probe", mode, "2001:db8::17", mode.StartsWith("dns") ? "53" : "34567", "64", "normal");
                checks.Add(new(mode, result.Success && result.Prefix == (mode.StartsWith("dns") ? "192.0.2.20" : "PROXIED"), result));
                File.WriteAllText(Path.Combine(results, "ipv6-checks.json"), JsonSerializer.Serialize(checks, Json));
            }
            var mapped = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address).First(entry => entry.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(entry)).MapToIPv6();
            foreach (var mode in new[] { "udp", "dns" })
            {
                var result = await RunWorkerAsync(executable, "probe", mode, mapped.ToString(), mode == "dns" ? "53" : "34567", "64", "normal");
                checks.Add(new("mapped-" + mode, result.Success && result.Prefix == (mode == "dns" ? "192.0.2.20" : "PROXIED"), result));
                File.WriteAllText(Path.Combine(results, "ipv6-checks.json"), JsonSerializer.Serialize(checks, Json));
            }
            var linkLocal = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
                .Select(entry => entry.Address).FirstOrDefault(entry => entry.AddressFamily == AddressFamily.InterNetworkV6 && entry.IsIPv6LinkLocal);
            if (linkLocal is not null)
            {
                foreach (var mode in new[] { "udp", "dns" })
                {
                    var result = await RunWorkerAsync(executable, "probe", mode, linkLocal.ToString(), mode == "dns" ? "53" : "34567", "64", "normal");
                    checks.Add(new("link-local-" + mode, result.Success && result.Prefix == (mode == "dns" ? "192.0.2.20" : "PROXIED"), result));
                    File.WriteAllText(Path.Combine(results, "ipv6-checks.json"), JsonSerializer.Serialize(checks, Json));
                }
            }
            await router.StopAsync();
            await router.StartAsync(new RoutingRequest(new ProxyEndpoint("127.0.0.1", (ushort)socks.Port), [executable],
                new RoutingOptions { BypassLan = false, IncludeChildProcesses = false, DnsServer = "[2606:4700:4700::1111]:53" }));
            var ipv4 = mapped.MapToIPv4();
            var ipv6Upstream = await RunWorkerAsync(executable, "probe", "dns", ipv4.ToString(), "53", "64", "normal");
            checks.Add(new("ipv6-dns-upstream", ipv6Upstream.Success && ipv6Upstream.Prefix == "192.0.2.20" &&
                socks.Observations.Any(observation => observation.Protocol == "UDP" && observation.Host == "2606:4700:4700::1111" && observation.Port == 53), ipv6Upstream));
            File.WriteAllText(Path.Combine(results, "ipv6-checks.json"), JsonSerializer.Serialize(checks, Json));
        }
        finally { await router.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        File.WriteAllText(Path.Combine(results, "socks-observations.json"), JsonSerializer.Serialize(socks.Observations.ToArray(), Json));
        return checks.All(check => check.Passed) ? 0 : 1;
    }

    private static async Task<string> ReadCommandAsync(string executable, params string[] args)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0) throw new IOException(executable + " failed.");
        return output;
    }

    private static async Task<int> AuditAsync(string applicationDirectory, string results)
    {
        Directory.CreateDirectory(results);
        var checks = new List<CheckResult>();
        void Check(string name, bool passed, object? evidence = null)
        {
            checks.Add(new(name, passed, evidence));
            File.WriteAllText(Path.Combine(results, "native-checks.json"), JsonSerializer.Serialize(checks, Json));
            Console.WriteLine((passed ? "PASS: " : "FAIL: ") + name);
        }
        var before = await NetworkSnapshotAsync();
        File.WriteAllText(Path.Combine(results, "network-before.json"), before);
        NativeLibrary.Load(Path.Combine(applicationDirectory, "nfapi.dll"));
        var redirector = NativeLibrary.Load(Path.Combine(applicationDirectory, "Redirector.bin"));
        NativeLibrary.SetDllImportResolver(typeof(NativeProcessRedirector).Assembly,
            (name, _, _) => name == "Redirector.bin" ? redirector : 0);
        var workers = Path.Combine(results, "Workers");
        Directory.CreateDirectory(workers);
        foreach (var name in new[] { "SelectedProbe.exe", "MiddleProbe.exe", "ChildProbe.exe", "UnselectedProbe.exe" })
            File.Copy(Environment.ProcessPath!, Path.Combine(workers, name), overwrite: true);
        var selected = Path.Combine(workers, "SelectedProbe.exe");
        var unselected = Path.Combine(workers, "UnselectedProbe.exe");
        var local = NetworkInterface.GetAllNetworkInterfaces().SelectMany(adapter => adapter.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address).First(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));
        await using var direct = new DirectFixture();
        await using var socks = new SocksFixture();
        var backend = new NativeProcessRedirector(applicationDirectory);
        var router = new ProcessRouter(backend);
        var stopDurations = new List<double>();
        var options = new RoutingOptions { BypassLan = false, IncludeChildProcesses = false, DnsServer = "9.9.9.9:53" };
        async Task Start(RoutingOptions policy, int? proxyPort = null)
        {
            await router.StartAsync(new RoutingRequest(new ProxyEndpoint("127.0.0.1", (ushort)(proxyPort ?? socks.Port)), [selected], policy));
        }
        async Task Stop()
        {
            var timer = Stopwatch.StartNew();
            await router.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            stopDurations.Add(timer.Elapsed.TotalMilliseconds);
            File.WriteAllText(Path.Combine(results, "stop-durations-ms.json"), JsonSerializer.Serialize(stopDurations, Json));
        }
        Task<ProbeResult> Probe(string exe, string protocol, IPAddress? destination = null, int? port = null, int size = 64, bool half = false, int generations = 0)
        {
            string[] arguments = [protocol, (destination ?? local).ToString(), (port ?? (protocol == "tcp" ? direct.TcpPort : protocol == "dns" ? 53 : direct.UdpPort)).ToString(), size.ToString(), half ? "half" : "normal"];
            return generations == 0 ? RunWorkerAsync(exe, ["probe", .. arguments])
                : RunWorkerAsync(exe, ["chain", generations.ToString(), .. arguments]);
        }
        async Task Expect(string name, string expected, Task<ProbeResult> operation)
        {
            var result = await operation;
            Check(name, result.Success && result.Prefix == expected, result);
        }
        try
        {
            await Expect("baseline TCP worker reaches the direct fixture", "DIRECT", Probe(selected, "tcp"));
            await Start(options);
            await Stop();
            Check("idle driver shutdown completes within a bounded wait", stopDurations[0] < 5000, stopDurations[0]);
            await Start(options);
            Check("starting transparent routing leaves system proxy, DNS settings and routes unchanged", before == await NetworkSnapshotAsync());
            foreach (var protocol in new[] { "tcp", "udp", "dns" })
            {
                var ingressBefore = backend.ReadRuleDownloads().Single().Bytes;
                await Expect("selected " + protocol + " uses SOCKS5", protocol == "dns" ? "192.0.2.20" : "PROXIED", Probe(selected, protocol));
                var ingressAfter = backend.ReadRuleDownloads().Single().Bytes;
                Check("selected " + protocol + " contributes inbound bytes to its exact rule", ingressAfter > ingressBefore);
                var count = socks.Observations.Count;
                await Expect("unselected " + protocol + " remains direct", protocol == "dns" ? "192.0.2.10" : "DIRECT", Probe(unselected, protocol));
                Check("unselected " + protocol + " produces no SOCKS5 request", socks.Observations.Count == count);
                Check("unselected " + protocol + " does not contribute to the selected rule", backend.ReadRuleDownloads().Single().Bytes == ingressAfter);
            }
            Check("process-owned DNS is sent to the configured upstream through SOCKS5", socks.Observations.Any(observation => observation.Protocol == "UDP" && observation.Host == "9.9.9.9" && observation.Port == 53));
            await Expect("disabled child matching leaves descendants direct", "DIRECT", Probe(selected, "tcp", generations: 2));
            await Expect("TCP half-close still delivers the remote response", "PROXIED", Probe(selected, "tcp", half: true));
            await Expect("large TCP payloads survive transparent relay", "PROXIED", Probe(selected, "tcp", size: 262144));
            await Expect("loopback stays direct even when LAN bypass is disabled", "DIRECT", Probe(selected, "tcp", IPAddress.Loopback));
            await Expect("IPv4-mapped IPv6 TCP endpoints use the selected rule", "PROXIED", Probe(selected, "tcp", local.MapToIPv6()));
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 16).Select(index => Probe(index % 2 == 0 ? selected : unselected, "tcp")));
            Check("concurrent selected and unselected TCP flows remain isolated", concurrent.Select((result, index) => result.Success && result.Prefix == (index % 2 == 0 ? "PROXIED" : "DIRECT")).All(value => value), concurrent);
            Check("the real backend reports forwarded traffic", backend.ReadTraffic().UploadedBytes > 0 && backend.ReadTraffic().DownloadedBytes > 0, backend.ReadTraffic());
            await CheckLiveRulesAsync(router, redirector, selected, unselected, local, direct, Check);
            await CheckDirectoryRulesAsync(router, workers, selected, local, direct, Check);
            Check("live additions leave system proxy, DNS settings and routes unchanged", before == await NetworkSnapshotAsync());
            await Stop();
            await Expect("stopping removes interception for new TCP connections", "DIRECT", Probe(selected, "tcp"));

            var appRoot = Path.Combine(workers, "App [+]");
            await router.StartAsync(new RoutingRequest(new ProxyEndpoint("127.0.0.1", (ushort)socks.Port), [], options)
                { DirectoryPaths = [appRoot] });
            var freshDirectory = Directory.CreateDirectory(Path.Combine(appRoot, "after-restart", "bin"));
            var fresh = Path.Combine(freshDirectory.FullName, "New.exe");
            File.Copy(Environment.ProcessPath!, fresh);
            await Expect("directory-only startup covers a new version's first TCP connection", "PROXIED", Probe(fresh, "tcp"));
            await Expect("an independent installation remains direct", "DIRECT", Probe(unselected, "tcp"));
            await Stop();

            using var existingParent = StartHelperParent(selected, local, direct.TcpPort, "existing");
            await WaitForMarkerAsync(Path.Combine(workers, "existing.ready"));
            await Start(options with { IncludeChildProcesses = true });
            await CheckDetachedHelperAsync(existingParent, workers, "existing", Check);
            using var newParent = StartHelperParent(selected, local, direct.TcpPort, "created");
            await WaitForMarkerAsync(Path.Combine(workers, "created.ready"));
            await CheckDetachedHelperAsync(newParent, workers, "created", Check);
            var descendantBefore = backend.ReadRuleDownloads().Single().Bytes;
            await Expect("enabled child matching covers multiple generations", "PROXIED", Probe(selected, "tcp", generations: 2));
            Check("a descendant's download is attributed to the matching ancestor rule", backend.ReadRuleDownloads().Single().Bytes > descendantBefore);
            await Expect("enabled child matching also covers descendant UDP", "PROXIED", Probe(selected, "udp", generations: 2));
            await Expect("enabled child matching also covers descendant-owned DNS", "192.0.2.20", Probe(selected, "dns", generations: 2));
            await Stop();

            await Start(options with { BypassLan = true });
            await Expect("LAN bypass preserves direct local-network connections", "DIRECT", Probe(selected, "tcp"));
            await Expect("LAN bypass covers IPv4-mapped IPv6 addresses", "DIRECT", Probe(selected, "tcp", local.MapToIPv6()));
            await Expect("selected public IPv4 TCP still uses SOCKS5 with LAN bypass enabled", "PROXIED", Probe(selected, "tcp", IPAddress.Parse("203.0.113.17")));
            var ipv6 = await Probe(selected, "tcp", IPAddress.Parse("2001:db8::17"));
            Check("selected public IPv6 TCP uses SOCKS5", ipv6.Success && ipv6.Prefix == "PROXIED", ipv6);
            await Expect("selected public IPv6 UDP uses SOCKS5", "PROXIED", Probe(selected, "udp", IPAddress.Parse("2001:db8::17")));
            await Expect("selected IPv6 process-owned DNS uses the configured SOCKS5 upstream", "192.0.2.20", Probe(selected, "dns", IPAddress.Parse("2001:db8::53")));
            await Stop();

            await Start(options with { EnableUdp = false });
            await Expect("disabling UDP keeps selected TCP proxied", "PROXIED", Probe(selected, "tcp"));
            await Expect("disabling UDP leaves selected UDP direct", "DIRECT", Probe(selected, "udp"));
            await Expect("disabling UDP also leaves process-owned DNS direct", "192.0.2.10", Probe(selected, "dns"));
            await Stop();

            var unused = new TcpListener(IPAddress.Loopback, 0);
            unused.Start();
            var closedPort = ((IPEndPoint)unused.LocalEndpoint).Port;
            unused.Stop();
            await Start(options, closedPort);
            var rejected = await Probe(selected, "tcp");
            Check("an unavailable SOCKS5 endpoint cannot cause selected traffic to fall back to direct", !rejected.Success, rejected);
            await Expect("an unavailable SOCKS5 endpoint cannot break an unselected process", "DIRECT", Probe(unselected, "tcp"));
            await Stop();
            await Expect("stopping after a proxy failure restores direct connections", "DIRECT", Probe(selected, "tcp"));

            socks.StallHandshakes = true;
            await Start(options);
            var accepted = socks.Accepted;
            var pending = Probe(selected, "tcp");
            var deadline = Stopwatch.StartNew();
            while (socks.Accepted == accepted && deadline.Elapsed < TimeSpan.FromSeconds(4)) await Task.Delay(25);
            Check("the cancellation fixture reaches a pending SOCKS5 handshake", socks.Accepted > accepted);
            var stopping = Stopwatch.StartNew();
            await Stop();
            Check("pending SOCKS5 I/O adds no unbounded delay to normal driver shutdown",
                stopping.Elapsed.TotalMilliseconds < Math.Max(stopDurations[0] + 1000, 4000) && stopping.Elapsed.TotalSeconds < 5,
                new { IdleMilliseconds = stopDurations[0], PendingMilliseconds = stopping.Elapsed.TotalMilliseconds });
            await pending;
            socks.StallHandshakes = false;
            await Start(options);
            await Expect("routing can restart after cancelling a pending connection", "PROXIED", Probe(selected, "tcp"));
            await Stop();
        }
        catch (Exception exception) { Check("native audit completed without an unexpected exception", false, exception.ToString()); }
        finally
        {
            try { await router.StopAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (Exception exception) { Check("final native cleanup", false, exception.ToString()); }
            var after = await NetworkSnapshotAsync();
            File.WriteAllText(Path.Combine(results, "network-after.json"), after);
            Check("stopping leaves system proxy, DNS settings and routes unchanged", before == after);
            File.WriteAllText(Path.Combine(results, "socks-observations.json"), JsonSerializer.Serialize(socks.Observations.ToArray(), Json));
        }
        return checks.All(check => check.Passed) ? 0 : 1;
    }
}
