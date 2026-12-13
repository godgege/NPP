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
    private readonly object _ruleLock = new();
    private string[] _rulePaths = [];
    public bool IsActive { get; private set; }

    public NativeProcessRedirector(string applicationDirectory, params string[] bypassDirectories)
        : this([applicationDirectory, .. bypassDirectories], new RedirectorApi(applicationDirectory),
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
        var rulePaths = request.RulePaths();
        var owners = rulePaths.Select(path => request.RuleOwners.GetValueOrDefault(path, string.Empty)).ToArray();
        if (!_api.SetPathRules(rulePaths, owners, live: false))
            throw new InvalidOperationException("重定向器拒绝程序路径规则。");
        foreach (var directory in _bypassDirectories.Distinct(StringComparer.OrdinalIgnoreCase))
            Set(RedirectorOption.AddBypassRule, ProcessPathRules.ForDirectory(directory));
        cancellationToken.ThrowIfCancellationRequested();
        // aio_init cleans its own native resources when it returns false.
        if (!await Task.Run(_api.Initialize, cancellationToken))
            throw new InvalidOperationException("进程重定向器启动失败，请检查驱动和代理配置。");
        lock (_ruleLock)
        {
            _rulePaths = rulePaths;
            IsActive = true;
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public Task ReplaceRulesAsync(IReadOnlyDictionary<string, string> rules, CancellationToken cancellationToken) =>
        Task.Run(() =>
        {
            var paths = rules.Keys.ToArray();
            var owners = paths.Select(path => rules[path]).ToArray();
            lock (_ruleLock)
            {
                if (!IsActive) throw new InvalidOperationException("分流已停止。");
                cancellationToken.ThrowIfCancellationRequested();
                if (!_api.SetPathRules(paths, owners, live: true))
                    throw new InvalidOperationException("重定向器未能替换分流规则。");
                _rulePaths = paths;
            }
        }, cancellationToken);

    public Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            lock (_ruleLock)
            {
                if (!IsActive) throw new InvalidOperationException("分流已停止。");
                var additions = paths.Except(_rulePaths, StringComparer.OrdinalIgnoreCase).ToArray();
                if (additions.Length == 0) return;

                var updated = _rulePaths.Concat(additions).ToArray();
                var patterns = additions.Select(ProcessPathRules.ForExecutable).ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                if (!_api.AppendRules(patterns))
                    throw new InvalidOperationException("重定向器未能添加应用规则。");
                _rulePaths = updated;
            }
        }, cancellationToken);
    }

    public Task RemoveExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            lock (_ruleLock)
            {
                if (!IsActive) throw new InvalidOperationException("分流已停止。");
                var removedPaths = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var indexes = new List<nuint>();
                var retained = new List<string>(_rulePaths.Length);
                for (var index = 0; index < _rulePaths.Length; index++)
                {
                    var path = _rulePaths[index];
                    if (removedPaths.Contains(path))
                        indexes.Add((nuint)index);
                    else
                        retained.Add(path);
                }
                if (indexes.Count == 0) return;

                var updated = retained.ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                if (!_api.RemoveRules(indexes.ToArray()))
                    throw new InvalidOperationException("重定向器未能移除应用规则。");
                _rulePaths = updated;
            }
        }, cancellationToken);
    }

    public async Task StopAsync()
    {
        if (!IsActive) return;
        await Task.Run(_api.Shutdown);
        lock (_ruleLock)
        {
            IsActive = false;
            _rulePaths = [];
        }
    }

    public TrafficSnapshot ReadTraffic() => IsActive ? _api.ReadTraffic() : default;

    public IReadOnlyList<RuleDownload> ReadRuleDownloads()
    {
        // An in-flight rule update can skip a sample without blocking the UI thread.
        if (!Monitor.TryEnter(_ruleLock)) return [];
        try
        {
            if (!IsActive || _rulePaths.Length == 0) return [];

            var totals = new ulong[_rulePaths.Length];
            if (!_api.TryReadRuleDownloads(totals)) return [];

            var snapshot = new RuleDownload[_rulePaths.Length];
            for (var index = 0; index < _rulePaths.Length; index++)
                snapshot[index] = new RuleDownload(_rulePaths[index], totals[index]);
            return snapshot;
        }
        finally { Monitor.Exit(_ruleLock); }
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
