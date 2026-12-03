using System.Diagnostics;
using Serilog;

namespace NPP.Nodes.V2rayN;

public sealed class EmbeddedV2rayNService
{
    private const string StoppedStatus = "v2rayN 尚未启动";
    private readonly NodeClientPaths _paths;
    private readonly V2rayNUpdateService _updates;
    private readonly SynchronizationContext _dispatcher;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private CancellationTokenSource _shutdown = new();
    private readonly EmbeddedWindow _window = new();
    private CompanionProcessJob? _job;
    private Process? _process;
    private bool _visible;
    private bool _stopping;
    private CancellationTokenSource? _startupCancellation;

    public event EventHandler? StateChanged;
    public bool IsReady => !_stopping && !IsStopping && _window.IsAttached && _process is { HasExited: false };
    public bool IsStarting { get; private set; }
    public bool IsStopping { get; private set; }
    public int? ProcessId => _process is { HasExited: false } process ? process.Id : null;
    public bool IsDownloading { get; private set; }
    public double? DownloadPercentage { get; private set; }
    public string StatusText { get; private set; } = StoppedStatus;
    public string RuntimeDirectory => Path.Combine(_paths.DataDirectory, "clients", "v2rayN");
    public CancellationToken ShutdownToken => _shutdown.Token;

    public EmbeddedV2rayNService(NodeClientPaths paths, V2rayNUpdateService updates, SynchronizationContext dispatcher)
    {
        _paths = paths;
        _updates = updates;
        _dispatcher = dispatcher;
    }

    public async Task EnsureStartedAsync(nint owner)
    {
        await _lifecycleLock.WaitAsync(_shutdown.Token);
        var applyingUpdate = false;
        using var startup = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        try
        {
            if (IsStopping)
                return;
            if (IsReady)
                return;

            IsStarting = true;
            _startupCancellation = startup;
            IsDownloading = _updates.IsDownloadRequired;
            DownloadPercentage = null;
            SetStatus(IsDownloading ? "正在准备下载 v2rayN…" : "正在准备 v2rayN…");
            var progress = new Progress<V2rayNDownloadProgress>(report =>
            {
                if (!IsStarting || !IsDownloading || _stopping || !ReferenceEquals(_startupCancellation, startup)) return;
                DownloadPercentage = report.Percentage;
                var message = report.Message;
                if (report.TotalBytes is > 0 && report.Percentage is { } percent)
                    message += $" {percent:0}% · {report.BytesReceived / 1048576d:0.0} / {report.TotalBytes.Value / 1048576d:0.0} MB";
                SetStatus(message);
            });
            await _updates.EnsureAvailableAsync(startup.Token, progress);
            IsDownloading = false;
            DownloadPercentage = null;
            SetStatus("正在启动 v2rayN…");
            _window.Create(owner);
            applyingUpdate = await Task.Run(() => _updates.ApplyPending(startup.Token), startup.Token);
            startup.Token.ThrowIfCancellationRequested();

            _job?.Dispose();
            _process?.Dispose();
            _job = new CompanionProcessJob();
            var startInfo = new ProcessStartInfo
            {
                FileName = Path.Combine(RuntimeDirectory, "v2rayN.exe"),
                WorkingDirectory = RuntimeDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            // Use the portable client's own defaults in an NPP-owned directory,
            // even if another v2rayN installation set this global environment flag.
            startInfo.Environment["V2RAYN_LOCAL_APPLICATION_DATA_V2"] = "0";
            var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 v2rayN。");
            _process = process;
            _job.Add(process);

            var trayRemoval = V2rayNPatch.TryRemoveStartupTrayIconAsync(process.Id,
                () => ReferenceEquals(process, _process) && !process.HasExited, startup.Token);
            var timeout = Stopwatch.StartNew();
            while (timeout.Elapsed < TimeSpan.FromSeconds(30))
            {
                startup.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException($"v2rayN 已退出（代码 {process.ExitCode}）。");
                var handle = EmbeddedWindow.FindMainWindow(process.Id);
                if (handle != 0)
                {
                    _window.Attach(handle);
                    if (trayRemoval.IsCompleted && !await trayRemoval)
                        V2rayNPatch.TryRemoveTrayIcon(process.Id);
                    if (applyingUpdate)
                    {
                        await Task.Run(_updates.CompleteUpdate);
                        applyingUpdate = false;
                    }
                    _window.SetVisible(_visible);
                    process.Exited += OnProcessExited;
                    process.EnableRaisingEvents = true;
                    IsStarting = false;
                    SetStatus("v2rayN 已就绪");
                    Log.Information("Embedded v2rayN started: PID {ProcessId}, directory {Directory}", process.Id, RuntimeDirectory);
                    return;
                }
                await Task.Delay(100, startup.Token);
            }
            throw new TimeoutException("v2rayN 窗口启动超时，可点击重试。");
        }
        catch (Exception exception)
        {
            if (_process is { } process)
            {
                process.Exited -= OnProcessExited;
                try
                {
                    if (!process.HasExited)
                        process.Kill(entireProcessTree: true);
                    if (applyingUpdate)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(timeout.Token);
                    }
                }
                catch (Exception cleanupError) { Log.Warning(cleanupError, "Failed to stop v2rayN after startup failure"); }
                process.Dispose();
                _process = null;
            }
            _job?.Dispose();
            _job = null;
            IsStarting = false;
            IsDownloading = false;
            DownloadPercentage = null;
            _window.ClearChild();
            _window.SetVisible(false);
            var error = exception is OperationCanceledException
                ? "操作已取消，可点击重试。"
                : $"v2rayN 启动失败：{exception.GetBaseException().Message}";
            if (applyingUpdate)
            {
                try
                {
                    await Task.Run(_updates.RollBackIncompleteUpdate);
                    error = "v2rayN 启动失败，已有数据已保留，可点击重试。";
                }
                catch (Exception rollbackError)
                {
                    Log.Error(rollbackError, "Could not restore the previous v2rayN runtime");
                }
            }
            SetStatus(error);
            if (exception is not OperationCanceledException)
                Log.Error(exception, "Embedded v2rayN startup failed");
            throw;
        }
        finally
        {
            _startupCancellation = null;
            _lifecycleLock.Release();
        }
    }

    public Task CancelStartupAsync() => _startupCancellation?.CancelAsync() ?? Task.CompletedTask;

    private void OnProcessExited(object? sender, EventArgs args)
    {
        _dispatcher.Post(_ =>
        {
            if (_stopping || IsStopping || !ReferenceEquals(sender, _process))
                return;
            _job?.Dispose();
            _job = null;
            _window.ClearChild();
            _window.SetVisible(false);
            SetStatus("v2rayN 已退出，点击重试可重新打开。");
        }, null);
    }

    private void SetStatus(string text)
    {
        StatusText = text;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetBounds(int x, int y, int width, int height) => _window.SetBounds(x, y, width, height);

    public void SetVisible(bool visible)
    {
        _visible = visible;
        _window.SetVisible(visible && IsReady);
    }

    public async Task StopClientAsync()
    {
        if (_stopping || IsStopping)
            return;

        IsStopping = true;
        SetStatus("正在停止 v2rayN…");
        Exception? failure = null;
        try
        {
            await CancelStartupAsync();
            await _lifecycleLock.WaitAsync(_shutdown.Token);
            try { await StopProcessCoreAsync(); }
            finally { _lifecycleLock.Release(); }
        }
        catch (Exception exception)
        {
            failure = exception;
            throw;
        }
        finally
        {
            IsStopping = false;
            if (!_stopping)
                SetStatus(failure is null ? StoppedStatus : $"停止失败：{failure.GetBaseException().Message}");
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        IsStopping = true;
        SetStatus("正在关闭 v2rayN…");
        await _shutdown.CancelAsync();
        await _lifecycleLock.WaitAsync();
        try { await StopProcessCoreAsync(); }
        finally
        {
            IsStopping = false;
            _lifecycleLock.Release();
        }
    }

    private async Task StopProcessCoreAsync()
    {
        try
        {
            if (_process is { } process)
            {
                process.Exited -= OnProcessExited;
                if (!process.HasExited)
                {
                    try { await Task.Run(_window.RequestShutdown); }
                    catch (Exception exception) { Log.Warning(exception, "Could not invoke the v2rayN Exit command"); }
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await process.WaitForExitAsync(timeout.Token); }
                    catch (OperationCanceledException)
                    {
                        Log.Warning("v2rayN did not exit in time; stopping the companion process tree");
                        if (!process.HasExited)
                            process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync();
                    }
                }
                process.Dispose();
                _process = null;
            }
        }
        finally
        {
            _job?.Dispose();
            _job = null;
            _window.Dispose();
            IsStarting = false;
            IsDownloading = false;
            DownloadPercentage = null;
        }
    }

    public async Task ResumeAfterFailedUpdateAsync(nint owner, bool restartClient)
    {
        if (!_stopping)
            return;
        _shutdown.Dispose();
        _shutdown = new CancellationTokenSource();
        _stopping = false;
        if (restartClient)
            await EnsureStartedAsync(owner);
        else
            SetStatus(StoppedStatus);
    }
}
