using Serilog;

namespace NPP.Routing;

public interface IRoutingBackend
{
    bool IsActive { get; }
    Task StartAsync(RoutingRequest request, CancellationToken cancellationToken);
    Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken);
    Task RemoveExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken);
    Task ReplaceRulesAsync(IReadOnlyDictionary<string, string> rules, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前分流后端不支持替换规则。");
    Task StopAsync();
    TrafficSnapshot ReadTraffic();
    IReadOnlyList<RuleDownload> ReadRuleDownloads() => [];
}

public sealed class ProcessRouter(IRoutingBackend backend)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    public bool IsStopped => !backend.IsActive;
    public TrafficSnapshot ReadTraffic() => backend.ReadTraffic();
    public IReadOnlyList<RuleDownload> ReadRuleDownloads() => backend.ReadRuleDownloads();

    public async Task StartAsync(RoutingRequest request, CancellationToken cancellationToken = default)
    {
        request = request.Normalize();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (backend.IsActive) throw new InvalidOperationException("应用分流已在运行。");
            try
            {
                await backend.StartAsync(request, cancellationToken);
                Log.Debug("Process routing started with {Files} exact paths and {Directories} directories",
                    request.ExecutablePaths.Count, request.DirectoryPaths.Count);
            }
            catch (Exception startError)
            {
                try { await backend.StopAsync(); }
                catch (Exception stopError)
                {
                    throw new AggregateException("分流启动失败，清理未完成。", startError, stopError);
                }
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await backend.StopAsync(); }
        finally { _gate.Release(); }
    }

    public Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        UpdateExecutablePathsAsync(paths, backend.AddExecutablePathsAsync, cancellationToken);

    public Task RemoveExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default) =>
        UpdateExecutablePathsAsync(paths, backend.RemoveExecutablePathsAsync, cancellationToken);

    public async Task ReplaceRulesAsync(IReadOnlyDictionary<string, string> rules, CancellationToken cancellationToken = default)
    {
        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, owner) in rules)
        {
            var key = Path.EndsInDirectorySeparator(path)
                ? ProcessPathRules.DirectoryKey(path)
                : ProcessPathRules.NormalizeExecutable(path);
            normalized.TryAdd(key, owner);
        }
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!backend.IsActive) throw new InvalidOperationException("分流已停止。");
            await backend.ReplaceRulesAsync(normalized, cancellationToken);
        }
        finally { _gate.Release(); }
    }

    private async Task UpdateExecutablePathsAsync(IReadOnlyList<string> paths,
        Func<IReadOnlyList<string>, CancellationToken, Task> update, CancellationToken cancellationToken)
    {
        var normalized = ProcessPathRules.NormalizeExecutables(paths);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!backend.IsActive) throw new InvalidOperationException("分流已停止。");
            await update(normalized, cancellationToken);
        }
        finally { _gate.Release(); }
    }
}
