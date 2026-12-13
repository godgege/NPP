using Microsoft.UI.Dispatching;
using Microsoft.Windows.Storage.Pickers;
using NPP.Models;
using NPP.Routing;
using NPP.Routing.Connectivity;
using NPP.Services;
using Serilog;
using static NPP.Models.ApplicationSelection;

namespace NPP.ViewModels;

public partial class MainViewModel
{
    private readonly HashSet<string> _applicationsBeingLaunched = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherQueueTimer? _applicationLaunchMonitor;
    private CancellationTokenSource? _applicationLaunchSession;
    private ProxyEndpoint? _applicationLaunchEndpoint;
    private bool _checkingApplicationProcesses;

    private Dictionary<string, ApplicationLaunchPreferences> ApplicationLaunchRules =>
        _appState.Settings.Routing.ApplicationLaunch;

    public Task SetApplicationAutoStartAsync(ApplicationListItem row, bool enabled)
    {
        if (!IsCurrentApplicationRow(row) || !row.CanEditAutoStart || row.AutoStart == enabled)
            return Task.CompletedTask;

        SaveApplicationLaunchConfiguration(row, GetApplicationLaunchPreferences(row) with { AutoStart = enabled });
        return TrackBackgroundOperationAsync(SaveSelectionAsync());
    }

    public Task SetApplicationDirectoryRoutingAsync(ApplicationListItem row, bool enabled)
    {
        if (!CanEditConfiguration || !IsCurrentApplicationRow(row) ||
            row.Kind != ApplicationTargetKind.Executable || row.IncludeDirectory == enabled)
            return Task.CompletedTask;

        // 手动添加的 EXE 勾选“同时代理目录及子目录中的 EXE”后，默认递归扫描该 EXE 的直接父目录。
        // 情况一。选中 MyApp\bin\app.exe，辅助 EXE 也在 MyApp\bin 或它的子目录时，默认范围已覆盖。
        // 情况二。选中 MyApp\bin\app.exe，辅助 EXE 位于 MyApp\helpers\helper.exe 时，
        // 默认扫描 MyApp\bin 会漏掉 helpers。通过“更改目录”选择共同父目录 MyApp，可覆盖两处。
        // 分流目录只决定代理范围，启动和重启仍使用最初选中的 EXE。
        var directory = enabled ? Path.GetDirectoryName(row.InstallPath) : null;
        return TrackBackgroundOperationAsync(ChangeApplicationDirectoryRoutingAsync(row, directory));
    }

    public async Task ChangeApplicationRoutingDirectoryAsync(ApplicationListItem row)
    {
        if (!CanEditConfiguration || !IsCurrentApplicationRow(row) || !row.IncludeDirectory)
            return;

        var picker = new FolderPicker(App.MainWindow.AppWindow.Id) { CommitButtonText = "选择分流目录" };
        if (await picker.PickSingleFolderAsync() is { } folder && CanEditConfiguration && IsCurrentApplicationRow(row))
            await TrackBackgroundOperationAsync(ChangeApplicationDirectoryRoutingAsync(row, NormalizePath(folder.Path)));
    }

    public async Task ChooseApplicationLaunchTargetAsync(ApplicationListItem row)
    {
        if (!CanEditConfiguration || !IsCurrentApplicationRow(row) || row.RuleGroup is null)
            return;

        var path = await PickExecutableAsync("选择启动程序");
        if (path is null || !CanEditConfiguration || !IsCurrentApplicationRow(row) || row.RuleGroup is null)
            return;

        path = NormalizePath(path);
        if (!IsRoutedExecutable(row, path) || !File.Exists(path))
        {
            ApplicationSelectionStatusText = "请选择此规则已分流的 EXE";
            return;
        }

        SaveApplicationLaunchConfiguration(row, GetApplicationLaunchPreferences(row) with { ExecutablePath = path });
        await TrackBackgroundOperationAsync(SaveSelectionAsync());
    }

    public Task LaunchOrRestartApplicationAsync(ApplicationListItem row)
    {
        if (!IsCurrentApplicationRow(row) || !row.CanLaunch || row.LaunchTarget is not { } target)
            return Task.CompletedTask;

        return TrackBackgroundOperationAsync(LaunchApplicationAsync(row, target, manual: true,
            restartRequested: row.IsApplicationRunning));
    }

    private async Task ChangeApplicationDirectoryRoutingAsync(ApplicationListItem row, string? directory)
    {
        using var cancellation = new CancellationTokenSource();
        _applicationSelectionCts = cancellation;
        IsUpdatingApplicationSelection = true;
        try
        {
            if (directory is not null && !await Task.Run(() => TryGetSafeDirectoryAttributes(directory, out var attributes) &&
                !attributes.HasFlag(FileAttributes.ReparsePoint)))
            {
                ApplicationSelectionStatusText = "无法访问分流目录";
                return;
            }

            var previous = row.RuleGroup?.RoutingRule;
            var directories = (previous?.Directories ?? []).Where(path =>
                !path.Equals(row.RoutingDirectory, StringComparison.OrdinalIgnoreCase)).ToList();
            if (directory != null && !directories.Contains(directory, StringComparer.OrdinalIgnoreCase))
                directories.Insert(0, directory);
            var scope = new ApplicationRoutingRule
            {
                Directories = directories, Executables = previous?.Executables ?? [row.InstallPath]
            };
            var replacement = new ProcessGroup { GroupName = row.Name, SourceKey = row.SourceKey };
            await Task.Run(() => SetGroupScope(replacement, scope, cancellation.Token), cancellation.Token);
            if (cancellation.IsCancellationRequested || !CanCommitConfiguration || !IsCurrentApplicationRow(row))
                return;

            if (!File.Exists(row.InstallPath))
            {
                ApplicationSelectionStatusText = "找不到此 EXE";
                return;
            }

            if (row.RuleGroup is { } group)
            {
                ProcessGroups[ProcessGroups.IndexOf(group)] = replacement;
                row.RuleGroup = replacement;
            }

            SaveApplicationLaunchConfiguration(row, GetApplicationLaunchPreferences(row) with { RoutingDirectory = directory });
            await SaveSelectionAsync();
            await ShowApplicationDetailsAsync(row);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _applicationSelectionCts = null;
            IsUpdatingApplicationSelection = false;
        }
    }

    private static IEnumerable<string> EnumerateManualApplicationExecutables(string path, string? directory,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
            yield break;

        yield return path;
        if (!string.IsNullOrEmpty(directory))
        {
            foreach (var exe in EnumerateExesSafe(directory, recursive: true, cancellationToken))
                yield return exe;
        }
    }

    private static List<ProcessEntry> CreateProcessEntries(IEnumerable<string> paths) => paths
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(path => path, StringComparer.OrdinalIgnoreCase)
        .Select(path => new ProcessEntry { FullPath = path })
        .ToList();

    private ApplicationLaunchPreferences GetApplicationLaunchPreferences(ApplicationListItem row) =>
        ApplicationLaunchRules.GetValueOrDefault(row.SourceKey) ?? new();

    private void SaveApplicationLaunchConfiguration(ApplicationListItem row, ApplicationLaunchPreferences preferences)
    {
        if (preferences is { AutoStart: false, ExecutablePath: null, RoutingDirectory: null })
            ApplicationLaunchRules.Remove(row.SourceKey);
        else
            ApplicationLaunchRules[row.SourceKey] = preferences;

        ConfigureApplicationLaunchRow(row);
    }

    private void ConfigureApplicationLaunchRow(ApplicationListItem row)
    {
        var preferences = GetApplicationLaunchPreferences(row);
        var target = row.Kind == ApplicationTargetKind.Executable
            ? ResolveApplicationLaunchTarget(row.InstallPath)
            : preferences.ExecutablePath is { } path && IsRoutedExecutable(row, path)
                ? ResolveApplicationLaunchTarget(path)
                : row.IsSelected ? row.InstalledApp?.LaunchTarget : null;
        if (target is not null && (!File.Exists(target.ExecutablePath) ||
            (row.IsSelected && !IsRoutedExecutable(row, target.ExecutablePath))))
            target = null;

        row.SetLaunchConfiguration(preferences, target);
        UpdateApplicationLaunchAvailability(row);
    }

    private ApplicationLaunchTarget ResolveApplicationLaunchTarget(string path)
    {
        var packagedTargets = _allApps.Select(app => app.LaunchTarget)
            .Where(target => target?.AppUserModelId is not null &&
                target.ExecutablePath.Equals(path, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return packagedTargets.Length == 1 && packagedTargets[0] is { } package ? package : new ApplicationLaunchTarget(path);
    }

    private static bool IsRoutedExecutable(ApplicationListItem row, string path) =>
        row.RuleGroup is { } group && IsRoutedExecutable(group, path);

    private static bool IsRoutedExecutable(ProcessGroup group, string path) =>
        group.ExactPaths.Contains(path, StringComparer.OrdinalIgnoreCase) ||
        group.RoutingRule?.Directories.Any(directory => IsWithinInstallPath(directory, path)) == true;

    private void UpdateApplicationLaunchAvailability(ApplicationListItem row) =>
        row.SetLaunchAvailability(CanBrowseApplications, CanEditConfiguration ||
            (CanStartStop && CurrentState == RoutingState.Running && _applicationLaunchSession is not null));

    private void BeginApplicationLaunchSession(bool launchAutomatically = true)
    {
        if (_applicationLaunchSession is not null || !ProxyEndpoint.TryCreate(ProxyHost, ProxyPort, out var endpoint) ||
            endpoint is null)
            return;

        var session = new CancellationTokenSource();
        _applicationLaunchSession = session;
        _applicationLaunchEndpoint = endpoint;
        UpdateApplicationLaunchMonitor();
        UpdateRuleEditState();
        if (launchAutomatically)
            _ = TrackBackgroundOperationAsync(AutoStartApplicationsAsync(endpoint, session.Token));
    }

    private void StopApplicationLaunchSession()
    {
        var session = _applicationLaunchSession;
        _applicationLaunchSession = null;
        _applicationLaunchEndpoint = null;
        RequestCancellation(session);
        session?.Dispose();
    }

    private async Task AutoStartApplicationsAsync(ProxyEndpoint endpoint, CancellationToken token)
    {
        var candidates = _applicationRows.Values.Where(row => row.CanEditAutoStart && row.AutoStart)
            .Select(row => row.SourceKey).ToArray();
        if (candidates.Length == 0)
            return;

        try
        {
            var result = await Socks5ConnectivityProbe.CheckEndpointWithRetriesAsync(endpoint, TimeSpan.FromSeconds(30), token);
            if (!result.Connected)
            {
                ApplicationSelectionStatusText = $"分流自启动失败。{result.Message}";
                Log.Warning("Applications were not started automatically: {Reason}", result.Message);
                return;
            }

            foreach (var sourceKey in candidates)
            {
                token.ThrowIfCancellationRequested();
                if (_applicationRows.GetValueOrDefault(sourceKey) is { CanEditAutoStart: true, AutoStart: true, LaunchTarget: { } target } row)
                    await LaunchApplicationAsync(row, target, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            ApplicationSelectionStatusText = "分流自启动失败，请查看日志";
            Log.Warning(exception, "Application auto-start failed");
        }
    }

    private async Task LaunchApplicationAsync(ApplicationListItem row, ApplicationLaunchTarget target,
        CancellationToken token = default, bool manual = false, bool restartRequested = false)
    {
        if (!_applicationsBeingLaunched.Add(target.ExecutablePath))
            return;

        row.IsLaunchInProgress = true;
        try
        {
            if (manual)
            {
                row.SelectionMessage = string.Empty;
                if (CurrentState == RoutingState.Stopped && !await StartAsync())
                {
                    if (!_isShuttingDown)
                        row.SelectionMessage = $"无法启动分流：{StatusText}";
                    return;
                }

                if (_isShuttingDown || !IsCurrentApplicationRow(row) || row.LaunchTarget != target ||
                    _applicationLaunchSession is not { } session || _applicationLaunchEndpoint is not { } endpoint)
                    return;

                token = session.Token;
                var result = await Socks5ConnectivityProbe.CheckEndpointAsync(endpoint, token);
                if (!result.Connected)
                {
                    row.SelectionMessage = result.Message;
                    return;
                }
            }

            if (restartRequested)
                await Task.Run(() => ApplicationLaunchService.RestartAsync(target, token), token);
            else
                await Task.Run(() => ApplicationLaunchService.Start(target, token), token);
            row.SelectionMessage = string.Empty;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            row.SelectionMessage = $"{(restartRequested ? "重启" : "启动")}失败：{exception.GetBaseException().Message}";
            Log.Warning(exception, "Failed to launch {Application}", target.ExecutablePath);
        }
        finally
        {
            row.IsLaunchInProgress = false;
            _applicationsBeingLaunched.Remove(target.ExecutablePath);
            await RefreshApplicationLaunchStatesAsync();
        }
    }

    private void InitializeApplicationLaunchMonitor()
    {
        _applicationLaunchMonitor = DispatcherQueue.GetForCurrentThread()?.CreateTimer();
        if (_applicationLaunchMonitor is { } monitor)
        {
            monitor.Interval = TimeSpan.FromSeconds(2);
            monitor.Tick += async (_, _) =>
            {
                await RefreshApplicationLaunchStatesAsync();
                await CheckForMissingInstallationAsync();
            };
        }
    }

    private void UpdateApplicationLaunchMonitor()
    {
        if (_applicationLaunchMonitor is not { } monitor)
            return;

        if (!_isShuttingDown && _applicationRows.Values.Any(row => row.IsSelected &&
            (row.LaunchTarget is not null || (IsRoutingRunning && TracksInstallRoot(row)))))
        {
            if (!monitor.IsRunning)
                monitor.Start();
            _ = RefreshApplicationLaunchStatesAsync();
        }
        else
        {
            monitor.Stop();
        }
    }

    private async Task RefreshApplicationLaunchStatesAsync()
    {
        if (_checkingApplicationProcesses || _isShuttingDown)
            return;

        var targets = _applicationRows.Values.Where(row => row.IsSelected && row.LaunchTarget is not null)
            .Select(row => (Row: row, Target: row.LaunchTarget!)).ToArray();
        if (targets.Length == 0)
            return;

        _checkingApplicationProcesses = true;
        try
        {
            var states = await Task.Run(() => targets.Select(item => ApplicationLaunchService.IsRunning(item.Target)).ToArray());
            for (var index = 0; index < targets.Length; index++)
            {
                var (row, target) = targets[index];
                if (!_isShuttingDown && IsCurrentApplicationRow(row) && row.LaunchTarget == target)
                    row.SetApplicationRunning(states[index]);
            }
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Unable to refresh application process state");
        }
        finally
        {
            _checkingApplicationProcesses = false;
        }
    }

    private void DisposeApplicationLaunchMonitor()
    {
        _applicationLaunchMonitor?.Stop();
        _applicationLaunchMonitor = null;
        StopApplicationLaunchSession();
    }
}
