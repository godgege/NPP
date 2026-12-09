using CommunityToolkit.Mvvm.ComponentModel;
using System.Diagnostics;
using Microsoft.UI.Dispatching;
using NPP.Models;
using NPP.Routing;
using NPP.Routing.Connectivity;
using Serilog;

namespace NPP.Services;

public partial class RoutingManager : ObservableObject
{
    private readonly ProcessRouter _router;
    private readonly ApplicationState _appState;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private IReadOnlyList<string> _currentExecutablePaths = [];
    private readonly Dictionary<string, ulong> _previousRuleTotals = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _trafficMonitorCts;
    private Task? _trafficMonitorTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartStop))]
    private RoutingState _currentState = RoutingState.Stopped;

    [ObservableProperty]
    private string _statusText = "等待操作";

    public bool CanStartStop => CurrentState is RoutingState.Stopped or RoutingState.Running;

    public IReadOnlyList<string> CurrentProcessNames => _currentExecutablePaths
        .Select(path => Path.GetFileName(path)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    internal event Action<IReadOnlyDictionary<string, double>>? RuleDownloadRatesUpdated;

    public RoutingManager(ProcessRouter router, ApplicationState appState)
    {
        _router = router;
        _appState = appState;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    }

    public async Task<bool> StartAsync(string proxyHost, string proxyPort, IReadOnlyCollection<ProcessEntry> processes)
    {
        var log = Log.ForContext("LogCategory", "应用分流");
        await _operationLock.WaitAsync();
        try
        {
            if (CurrentState == RoutingState.Running)
                return true;

            proxyHost = proxyHost.Trim();
            proxyPort = proxyPort.Trim();
            if (string.IsNullOrWhiteSpace(proxyHost))
            {
                StatusText = "请输入代理地址";
                return false;
            }

            if (!ushort.TryParse(proxyPort, out var port) || port == 0)
            {
                StatusText = "请输入有效的端口（1-65535）";
                return false;
            }

            var selectedProcesses = processes
                .Where(p => p.IsSelected)
                .Where(p => !string.IsNullOrWhiteSpace(p.FileName))
                .Where(p => File.Exists(p.FullPath))
                .GroupBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToArray();

            if (selectedProcesses.Length == 0)
            {
                StatusText = processes.Any(process => process.IsSelected)
                    ? "所选程序不存在或已移动，请重新选择应用或进程。"
                    : "请先在下方勾选至少一个应用。";
                return false;
            }

            CurrentState = RoutingState.Starting;
            var paths = selectedProcesses.Select(process => process.FullPath).ToArray();
            SetCurrentExecutablePaths(paths);
            StatusText = "启动中...";
            var options = _appState.Settings.Routing.Advanced with { };
            var endpoint = new ProxyEndpoint(proxyHost, port);
            await _router.StartAsync(new RoutingRequest(endpoint, paths, options));
            CurrentState = RoutingState.Running;
            StatusText = "运行中 - 暂无转发流量";
            log.Information("已启用 {Count} 条程序路径规则，代理 {Endpoint}。等待应用建立连接。", paths.Length, endpoint.Display);
            StartTrafficMonitor();
            return true;
        }
        catch (Exception ex)
        {
            await StopTrafficMonitorAsync();
            log.Error(ex, "无法启用应用分流，代理地址 {Host}，端口 {Port}", proxyHost, proxyPort);
            if (_router.IsStopped)
            {
                SetCurrentExecutablePaths([]);
                StatusText = $"启动失败: {GetFailureMessage(ex)}";
                CurrentState = RoutingState.Stopped;
            }
            else
            {
                StatusText = $"启动失败且未完全停止: {GetFailureMessage(ex)}";
                CurrentState = RoutingState.Running;
            }

            return false;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task AddApplicationRulesAsync(IReadOnlyList<ProcessEntry> processes, CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CurrentState != RoutingState.Running)
                throw new InvalidOperationException("分流已停止。");

            var paths = processes.Where(process => process.IsSelected).Select(process => process.FullPath).ToArray();
            if (paths.Length == 0 || paths.Any(path => !File.Exists(path)))
                throw new InvalidOperationException("应用的可执行文件已移动或无法访问，请刷新后重试。");
            var updated = _currentExecutablePaths.Concat(paths)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

            await _router.AddExecutablePathsAsync(paths, cancellationToken);
            SetCurrentExecutablePaths(updated);
        }
        finally { _operationLock.Release(); }
    }

    public async Task RemoveApplicationRulesAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CurrentState != RoutingState.Running)
                throw new InvalidOperationException("分流已停止。");

            var retained = _currentExecutablePaths.Except(paths, StringComparer.OrdinalIgnoreCase).ToArray();
            await _router.RemoveExecutablePathsAsync(paths, cancellationToken);
            foreach (var path in paths)
                _previousRuleTotals.Remove(path);
            SetCurrentExecutablePaths(retained);
        }
        finally { _operationLock.Release(); }
    }

    private void SetCurrentExecutablePaths(IReadOnlyList<string> paths)
    {
        _currentExecutablePaths = paths;
        OnPropertyChanged(nameof(CurrentProcessNames));
    }

    public Task<bool> StopAsync()
    {
        return StopCoreAsync(throwOnFailure: false);
    }

    public async Task StopForUpdateAsync()
    {
        await StopCoreAsync(throwOnFailure: true);
    }

    private async Task<bool> StopCoreAsync(bool throwOnFailure)
    {
        var log = Log.ForContext("LogCategory", "应用分流");
        await _operationLock.WaitAsync();
        try
        {
            CurrentState = RoutingState.Stopping;
            StatusText = "停止中...";
            await StopTrafficMonitorAsync();
            await _router.StopAsync();

            SetCurrentExecutablePaths([]);
            CurrentState = RoutingState.Stopped;
            StatusText = "已停止";
            log.Information("应用分流已停止");
            return true;
        }
        catch (Exception ex)
        {
            log.Error(ex, "停止应用分流失败");
            StatusText = $"停止失败: {GetFailureMessage(ex)}";
            CurrentState = RoutingState.Running;
            if (throwOnFailure)
                throw;

            return false;
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private void StartTrafficMonitor()
    {
        _previousRuleTotals.Clear();
        var cts = new CancellationTokenSource();
        _trafficMonitorCts = cts;
        _trafficMonitorTask = MonitorTrafficAsync(cts.Token);
    }

    private async Task StopTrafficMonitorAsync()
    {
        var cts = _trafficMonitorCts;
        var task = _trafficMonitorTask;
        if (cts == null)
            return;

        try
        {
            await cts.CancelAsync();
            if (task != null)
                await task;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // Traffic reporting must never prevent the redirector itself from
            // releasing its driver, rules and update-locked files.
            Log.Warning(ex, "Traffic monitor failed while stopping");
        }
        finally
        {
            cts.Dispose();
            if (ReferenceEquals(cts, _trafficMonitorCts))
            {
                _trafficMonitorCts = null;
                _trafficMonitorTask = null;
            }
        }
    }

    private static string GetFailureMessage(Exception exception)
    {
        return exception.GetBaseException().Message;
    }

    private async Task MonitorTrafficAsync(CancellationToken token)
    {
        var hasLoggedTraffic = false;
        var lastSample = Stopwatch.GetTimestamp();

        while (true)
        {
            await Task.Delay(1000, token);

            var traffic = _router.ReadTraffic();
            var upload = traffic.UploadedBytes;
            var download = traffic.DownloadedBytes;
            var total = upload + download;

            UpdateStatusText(total == 0
                ? "运行中 - 暂无转发流量"
                : $"运行中 - 上传 {FormatBytes(upload)} / 下载 {FormatBytes(download)}");

            if (total > 0 && !hasLoggedTraffic)
            {
                Log.ForContext("LogCategory", "分流流量").Information("已检测到转发流量，上传 {Upload}，下载 {Download}",
                    FormatBytes(upload), FormatBytes(download));
                hasLoggedTraffic = true;
            }

            var now = Stopwatch.GetTimestamp();
            var rules = _router.ReadRuleDownloads();
            if (rules.Count == 0) continue;
            var seconds = Stopwatch.GetElapsedTime(lastSample, now).TotalSeconds;
            lastSample = now;

            var rates = new Dictionary<string, double>(rules.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
            {
                var previous = _previousRuleTotals.GetValueOrDefault(rule.ExecutablePath);
                rates[rule.ExecutablePath] = rule.Bytes >= previous ? (rule.Bytes - previous) / seconds : 0;
                _previousRuleTotals[rule.ExecutablePath] = rule.Bytes;
            }
            void PublishRates()
            {
                if (!token.IsCancellationRequested)
                    RuleDownloadRatesUpdated?.Invoke(rates);
            }
            if (_dispatcherQueue.HasThreadAccess) PublishRates();
            else _dispatcherQueue.TryEnqueue(PublishRates);
        }
    }

    internal static string FormatBytes(ulong bytes)
    {
        string[] suffixes = ["B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB"];
        var value = (double)bytes;
        var index = 0;

        while (value >= 1024 && index < suffixes.Length - 1)
        {
            value /= 1024;
            index++;
        }

        return $"{value:0.##} {suffixes[index]}";
    }
    private void UpdateStatusText(string value)
    {
        if (_dispatcherQueue.HasThreadAccess)
        {
            StatusText = value;
            return;
        }

        _dispatcherQueue.TryEnqueue(() => StatusText = value);
    }
}
