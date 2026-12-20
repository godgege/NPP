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
    private Dictionary<string, string> _activeRules = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ulong> _previousRuleTotals = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _trafficMonitorCts;
    private Task? _trafficMonitorTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartStop))]
    public partial RoutingState CurrentState { get; set; } = RoutingState.Stopped;

    [ObservableProperty]
    public partial string StatusText { get; set; } = "等待操作";

    public bool CanStartStop => CurrentState is RoutingState.Stopped or RoutingState.Running;

    public IReadOnlyList<string> CurrentProcessNames => _activeRules.Keys
        .Select(path => Path.GetFileName(Path.TrimEndingDirectorySeparator(path)))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    internal event Action<IReadOnlyDictionary<string, double>>? RuleDownloadRatesUpdated;

    public RoutingManager(ProcessRouter router, ApplicationState appState)
    {
        _router = router;
        _appState = appState;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    }

    public async Task<bool> StartAsync(string proxyHost, string proxyPort, IReadOnlyCollection<ProcessGroup> groups)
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

            var rules = BuildRules(groups);
            if (rules.Count == 0)
            {
                StatusText = groups.Count > 0
                    ? "所选程序不存在或已移动，请重新选择应用或进程。"
                    : "请先在下方勾选至少一个应用。";
                return false;
            }

            CurrentState = RoutingState.Starting;
            var paths = rules.Keys.Where(path => !Path.EndsInDirectorySeparator(path)).ToArray();
            var directories = rules.Keys.Where(path => Path.EndsInDirectorySeparator(path)).ToArray();
            StatusText = "启动中...";
            var options = _appState.Settings.Routing.Advanced with { };
            var endpoint = new ProxyEndpoint(proxyHost, port);
            await _router.StartAsync(new RoutingRequest(endpoint, paths, options)
            {
                DirectoryPaths = directories, RuleOwners = rules
            });
            SetActiveRules(rules);
            CurrentState = RoutingState.Running;
            StatusText = "运行中 - 暂无转发流量";
            log.Information("已启用 {Files} 条精确路径和 {Directories} 条目录规则，代理 {Endpoint}。",
                paths.Length, directories.Length, endpoint.Display);
            StartTrafficMonitor();
            return true;
        }
        catch (Exception ex)
        {
            await StopTrafficMonitorAsync();
            log.Error(ex, "无法启用应用分流，代理地址 {Host}，端口 {Port}", proxyHost, proxyPort);
            if (_router.IsStopped)
            {
                SetActiveRules(new(StringComparer.OrdinalIgnoreCase));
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

    private static Dictionary<string, string> BuildRules(IEnumerable<ProcessGroup> groups)
    {
        var rules = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            foreach (var directory in group.RoutingRule?.Directories ?? [])
                rules.TryAdd(ProcessPathRules.DirectoryKey(directory), group.SourceKey);
            foreach (var path in group.ExactPaths)
                if (group.RoutingRule != null || File.Exists(path))
                    rules.TryAdd(Path.GetFullPath(path), group.SourceKey);
        }
        return rules;
    }

    public async Task ReplaceApplicationRulesAsync(IEnumerable<ProcessGroup> groups, CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CurrentState != RoutingState.Running)
                throw new InvalidOperationException("分流已停止。");

            var updated = BuildRules(groups);
            if (updated.Count == _activeRules.Count &&
                updated.All(pair => _activeRules.GetValueOrDefault(pair.Key) == pair.Value)) return;
            await _router.ReplaceRulesAsync(updated, cancellationToken);
            foreach (var (key, owner) in _activeRules)
                if (updated.GetValueOrDefault(key) != owner) _previousRuleTotals.Remove(key);
            SetActiveRules(updated);
        }
        finally { _operationLock.Release(); }
    }

    private void SetActiveRules(Dictionary<string, string> rules)
    {
        _activeRules = rules;
        OnPropertyChanged(nameof(CurrentProcessNames));
    }

    public async Task<bool> StopAsync()
    {
        var log = Log.ForContext("LogCategory", "应用分流");
        await _operationLock.WaitAsync();
        try
        {
            CurrentState = RoutingState.Stopping;
            StatusText = "停止中...";
            await StopTrafficMonitorAsync();
            await _router.StopAsync();

            SetActiveRules(new(StringComparer.OrdinalIgnoreCase));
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
                if (!_activeRules.TryGetValue(rule.ExecutablePath, out var owner)) continue;
                var previous = _previousRuleTotals.GetValueOrDefault(rule.ExecutablePath);
                rates[owner] = rates.GetValueOrDefault(owner) +
                    (rule.Bytes >= previous ? (rule.Bytes - previous) / seconds : 0);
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
