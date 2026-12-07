using System.Net;
using System.Net.Sockets;
using NPP.Routing.Interop;

namespace NPP.Routing;

public sealed class NativeProcessRedirector : IRoutingBackend
{
    private readonly string[] _bypassDirectories;
    private readonly IRedirectorApi _api;
    private readonly Func<CancellationToken, Task> _prepare;
    private readonly Func<string, CancellationToken, Task<IPAddress>> _resolve;
    private string[] _rulePaths = [];
    public bool IsActive { get; private set; }

    public NativeProcessRedirector(string applicationDirectory, params string[] bypassDirectories)
        : this([applicationDirectory, .. bypassDirectories], new RedirectorApi(),
            token => WindowsRoutingPlatform.PrepareAsync(applicationDirectory, token), ResolveAsync) { }

    internal NativeProcessRedirector(string[] bypassDirectories, IRedirectorApi api,
        Func<CancellationToken, Task> prepare, Func<string, CancellationToken, Task<IPAddress>> resolve)
    {
        _bypassDirectories = bypassDirectories;
        _api = api;
        _prepare = prepare;
        _resolve = resolve;
    }

    public async Task StartAsync(RoutingRequest request, CancellationToken cancellationToken)
    {
        if (IsActive) throw new InvalidOperationException("重定向器已在运行。");
        var proxyAddress = await _resolve(request.Proxy.Host, cancellationToken);
        await _prepare(cancellationToken);
        var dns = IPEndPoint.Parse(request.Options.DnsServer);
        Set(RedirectorOption.FilterLoopback, false);
        Set(RedirectorOption.FilterLan, !request.Options.BypassLan);
        Set(RedirectorOption.IncludeChildren, request.Options.IncludeChildProcesses);
        Set(RedirectorOption.FilterIcmp, false);
        Set(RedirectorOption.FilterTcp, true);
        Set(RedirectorOption.FilterUdp, request.Options.EnableUdp);
        Set(RedirectorOption.FilterDns, request.Options.EnableUdp);
        // This native flag releases unmatched UDP endpoints and is required for process isolation.
        Set(RedirectorOption.ProcessIsolation, true);
        Set(RedirectorOption.ProxyDns, true);
        Set(RedirectorOption.DnsHost, dns.Address.ToString());
        Set(RedirectorOption.DnsPort, dns.Port.ToString());
        Set(RedirectorOption.ProxyHost, proxyAddress.ToString());
        Set(RedirectorOption.ProxyPort, request.Proxy.Port.ToString());
        Set(RedirectorOption.Username, string.Empty);
        Set(RedirectorOption.Password, string.Empty);
        Set(RedirectorOption.ClearRules, string.Empty);
        var rulePaths = request.ExecutablePaths.ToArray();
        foreach (var path in rulePaths) Set(RedirectorOption.AddProcessRule, ProcessPathRules.ForExecutable(path));
        foreach (var directory in _bypassDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            Set(RedirectorOption.AddBypassRule, ProcessPathRules.ForDirectory(directory));
        cancellationToken.ThrowIfCancellationRequested();
        // aio_init cleans its own native resources when it returns false.
        if (!await Task.Run(_api.Initialize, cancellationToken))
            throw new InvalidOperationException("进程重定向器启动失败，请检查驱动和代理配置。");
        _rulePaths = rulePaths;
        IsActive = true;
        cancellationToken.ThrowIfCancellationRequested();
    }

    public async Task StopAsync()
    {
        if (!IsActive) return;
        await Task.Run(_api.Shutdown);
        IsActive = false;
        _rulePaths = [];
    }

    public TrafficSnapshot ReadTraffic() => IsActive ? _api.ReadTraffic() : default;

    public IReadOnlyList<RuleDownload> ReadRuleDownloads()
    {
        var paths = _rulePaths;
        if (!IsActive || paths.Length == 0) return [];

        var totals = new ulong[paths.Length];
        if (!_api.TryReadRuleDownloads(totals)) return [];

        var snapshot = new RuleDownload[paths.Length];
        for (var index = 0; index < paths.Length; index++)
            snapshot[index] = new RuleDownload(paths[index], totals[index]);
        return snapshot;
    }
    private void Set(RedirectorOption option, bool value) => Set(option, value ? "true" : "false");
    private void Set(RedirectorOption option, string value)
    {
        if (!_api.Set(option, value)) throw new InvalidOperationException($"重定向器拒绝配置项 {option}。");
    }

    private static async Task<IPAddress> ResolveAsync(string host, CancellationToken token)
    {
        IPAddress? address;
        if (!IPAddress.TryParse(host, out address))
        {
            var addresses = await Dns.GetHostAddressesAsync(host, token).WaitAsync(TimeSpan.FromSeconds(3), token);
            address = addresses.FirstOrDefault(value => value.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        if (address is null || (address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId != 0))
            throw new ArgumentException("无法解析 SOCKS5 地址，或地址包含不支持的 IPv6 作用域。");
        return address;
    }
}
