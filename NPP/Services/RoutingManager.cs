using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using NPP.Models;
using NPP.Routing;
using NPP.Routing.Connectivity;
using Serilog;

namespace NPP.Services;

public partial class RoutingManager : ObservableObject
{
    private const ulong TrafficLogStepBytes = 1024 * 1024;

    private readonly ProcessRouter _router;
    private readonly ApplicationState _appState;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private IReadOnlyList<string> _currentProcessNames = Array.Empty<string>();
    private CancellationTokenSource? _trafficMonitorCts;
    private Task? _trafficMonitorTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStartStop))]
    private RoutingState _currentState = RoutingState.Stopped;

    [ObservableProperty]
    private string _statusText = "等待操作";

    public bool CanStartStop => CurrentState is RoutingState.Stopped or RoutingState.Running;

    public IReadOnlyList<string> CurrentProcessNames => _currentProcessNames;

    public RoutingManager(ProcessRouter router, ApplicationState appState)
    {
        _router = router;
        _appState = appState;
        _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    }

    public async Task<bool> StartAsync(string proxyHost, string proxyPort, IReadOnlyCollection<ProcessEntry> processes)
    {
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
                    : "请先在下方勾选至少一个应用，或通过“目录查找”添加进程。";
                return false;
            }

            CurrentState = RoutingState.Starting;
            _currentProcessNames = selectedProcesses.Select(process => process.FileName)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            OnPropertyChanged(nameof(CurrentProcessNames));
            StatusText = "启动中...";
            var options = _appState.Settings.Routing.Advanced with { };
            var paths = selectedProcesses.Select(process => process.FullPath).ToArray();
            Log.Information("Starting process routing -> {Host}:{Port}, processes: {Processes}",
                proxyHost, port, string.Join(", ", _currentProcessNames));
            await _router.StartAsync(new RoutingRequest(new ProxyEndpoint(proxyHost, port), paths, options));
            CurrentState = RoutingState.Running;
            StatusText = "运行中 - 暂无转发流量";
            StartTrafficMonitor();
            Log.Information("Redirector started successfully");
            return true;
        }
        catch (Exception ex)
        {
            await StopTrafficMonitorAsync();
            Log.Error(ex, "Redirector start failed");
            if (_router.IsStopped)
            {
                _currentProcessNames = Array.Empty<string>();
                OnPropertyChanged(nameof(CurrentProcessNames));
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
        await _operationLock.WaitAsync();
        try
        {
            CurrentState = RoutingState.Stopping;
            StatusText = "停止中...";
            await StopTrafficMonitorAsync();
            await _router.StopAsync();

            _currentProcessNames = Array.Empty<string>();
            OnPropertyChanged(nameof(CurrentProcessNames));
            CurrentState = RoutingState.Stopped;
            StatusText = "已停止";
            Log.Information("Redirector stopped");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Redirector stop failed");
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
        ulong lastLoggedTotal = 0;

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

            if (total > 0 && (lastLoggedTotal == 0 || total - lastLoggedTotal >= TrafficLogStepBytes))
            {
                Log.Debug("Redirector traffic: UP {Upload}, DOWN {Download}",
                    FormatBytes(upload), FormatBytes(download));
                lastLoggedTotal = total;
            }
        }
    }

    private static string FormatBytes(ulong bytes)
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
