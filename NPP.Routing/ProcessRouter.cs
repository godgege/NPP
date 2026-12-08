using Serilog;

namespace NPP.Routing;

public interface IRoutingBackend
{
    bool IsActive { get; }
    Task StartAsync(RoutingRequest request, CancellationToken cancellationToken);
    Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken);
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
                Log.Debug("Process routing started for {Count} executable paths", request.ExecutablePaths.Count);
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

    public async Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        var normalized = ProcessPathRules.NormalizeExecutables(paths);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (!backend.IsActive) throw new InvalidOperationException("分流已停止。");
            await backend.AddExecutablePathsAsync(normalized, cancellationToken);
        }
        finally { _gate.Release(); }
    }
}
