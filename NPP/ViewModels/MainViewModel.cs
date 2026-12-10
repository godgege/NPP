using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.Windows.Storage.Pickers;
using NPP.Models;
using NPP.Services;
using NPP.Routing;
using NPP.Configuration;

namespace NPP.ViewModels;

public partial class MainViewModel : ObservableObject, IDisposable
{
    private const string AppSourcePrefix = "app|";
    private const string DirectorySourcePrefix = "directory|";
    private const string FileSourcePrefix = "file|";
    private readonly ApplicationState _appState;
    private readonly RoutingManager _routingManager;
    private readonly SettingsStore _settingsStore;
    private readonly IAppDiscoveryService _appDiscovery;
    private const string Socks5Protocol = "SOCKS5";
    private List<InstalledApp> _allApps = new();
    private Dictionary<string, ApplicationListItem> _applicationRows = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource _applicationPreviewCancellation = new();
    private CancellationTokenSource? _saveCts;
    private readonly object _operationSync = new();
    private readonly object _initializationSync = new();
    private readonly HashSet<string> _explicitlyRemovedSourceKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<Task> _backgroundOperations = [];
    private Task _activeOperation = Task.CompletedTask;
    private Task? _initializationTask;
    private bool _isShuttingDown;
    private bool _shellInitialized;
    private bool _isInitializing;
    private bool _homeInitializationSucceeded;
    private bool _isStartingRouting;
    private bool _reconcileAfterStop;
    private CancellationTokenSource? _applicationSelectionCts;
    private CancellationTokenSource? _appRefreshCts;

    [ObservableProperty]
    private bool _isRefreshingApps;

    [ObservableProperty]
    private bool _isHomeLoading = true;

    [ObservableProperty]
    private string _homeLoadError = string.Empty;

    [ObservableProperty]
    private string _proxyHost = string.Empty;

    [ObservableProperty]
    private string _proxyPort = string.Empty;

    [ObservableProperty]
    private string _searchText = string.Empty;

    private bool _isUpdatingApplicationSelection;

    private string _applicationSelectionStatusText = string.Empty;

    public bool IsUpdatingApplicationSelection
    {
        get => _isUpdatingApplicationSelection;
        private set
        {
            if (!SetProperty(ref _isUpdatingApplicationSelection, value))
                return;

            OnApplicationSelectionUpdateStateChanged();
        }
    }

    public string ApplicationSelectionStatusText
    {
        get => _applicationSelectionStatusText;
        private set
        {
            if (SetProperty(ref _applicationSelectionStatusText, value))
                OnPropertyChanged(nameof(ApplicationSelectionStatusVisibility));
        }
    }

    public Visibility ApplicationSelectionStatusVisibility => string.IsNullOrEmpty(ApplicationSelectionStatusText)
        ? Visibility.Collapsed
        : Visibility.Visible;

    public string SelectedProxyProtocol { get; set; } = Socks5Protocol;

    public IReadOnlyList<string> ProxyProtocols { get; } = [Socks5Protocol];

    public RoutingState CurrentState => _routingManager.CurrentState;
    public bool IsRoutingRunning => CurrentState == RoutingState.Running;

    public Visibility RunningApplicationSelectionVisibility => CurrentState == RoutingState.Running
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string StatusText => _routingManager.StatusText;

    public string RoutingButtonText => CurrentState switch
    {
        RoutingState.Stopped => "启动分流",
        RoutingState.Running => "停止分流",
        RoutingState.Starting => "启动中…",
        RoutingState.Stopping => "停止中…",
        _ => "状态未知"
    };

    public string RoutingButtonGlyph => CurrentState == RoutingState.Running ? "\uE71A" : "\uE768";

    public Brush RoutingStatusBrush => new SolidColorBrush(CurrentState switch
    {
        RoutingState.Running => ColorHelper.FromArgb(255, 30, 166, 114),
        RoutingState.Starting or RoutingState.Stopping => ColorHelper.FromArgb(255, 224, 151, 42),
        _ => ColorHelper.FromArgb(255, 139, 151, 168)
    });

    public bool IsHomeLoaded => !IsHomeLoading && _homeInitializationSucceeded;

    public Visibility HomeLoadingVisibility => IsHomeLoading ? Visibility.Visible : Visibility.Collapsed;

    public Visibility HomeErrorVisibility => !IsHomeLoading && !_homeInitializationSucceeded
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool CanRetryHomeLoad => !IsHomeLoading && !_homeInitializationSucceeded;

    public bool CanEditConfiguration => CanCommitConfiguration && !IsUpdatingApplicationSelection && !IsRefreshingApps;

    private bool CanChangeApplicationListWhileRunning => CanCommitApplicationSelection &&
                                                     CurrentState == RoutingState.Running &&
                                                     !IsUpdatingApplicationSelection &&
                                                     !IsRefreshingApps;

    private bool CanAddApplicationFile => CanEditConfiguration || CanChangeApplicationListWhileRunning;

    public bool CanBrowseApplications => IsHomeLoaded && !_isShuttingDown;

    public bool CanRefreshApps => CanBrowseApplications && !IsRefreshingApps && !IsUpdatingApplicationSelection && !_isStartingRouting;

    public string RefreshAppsButtonText => IsRefreshingApps ? "刷新中…" : "刷新";

    private bool CanCommitApplicationSelection => IsHomeLoaded &&
                                                 _homeInitializationSucceeded &&
                                                 !_isShuttingDown &&
                                                 !_isStartingRouting;

    private bool CanCommitConfiguration => CanCommitApplicationSelection && CurrentState == RoutingState.Stopped;

    public BulkObservableCollection<ApplicationListItem> FilteredApps { get; } = new();

    public ObservableCollection<ProcessGroup> ProcessGroups { get; } = new();

    public string SelectedAppsTitle => $"已勾选 {ProcessGroups.Count} 个应用";
    public Visibility ClearApplicationSelectionVisibility => ProcessGroups.Count == 0
        ? Visibility.Collapsed
        : Visibility.Visible;

    public Visibility ApplicationListEmptyVisibility => FilteredApps.Count == 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public bool CanStartStop => IsHomeLoaded &&
                                _homeInitializationSucceeded &&
                                !_isShuttingDown &&
                                !_isStartingRouting &&
                                (!IsUpdatingApplicationSelection || CurrentState == RoutingState.Running) &&
                                _routingManager.CanStartStop;

    public event EventHandler<string>? RoutingStartFailed;
    public event EventHandler<string>? RoutingStopFailed;

    public MainViewModel(ApplicationState appState, RoutingManager routingManager, SettingsStore settingsStore,
        IAppDiscoveryService appDiscovery)
    {
        _appState = appState;
        _routingManager = routingManager;
        _settingsStore = settingsStore;
        _appDiscovery = appDiscovery;
        _routingManager.PropertyChanged += RoutingManager_PropertyChanged;
        _routingManager.RuleDownloadRatesUpdated += UpdateRuleDownloadRates;
        InitializeApplicationLaunchMonitor();
    }

    public AdvancedProxySettings GetAdvancedProxySettings()
    {
        var config = _appState.Settings.Routing.Advanced;
        var dnsHost = TryNormalizeDnsEndpoint(config.DnsServer, out var normalizedDnsHost)
            ? normalizedDnsHost
            : new RoutingOptions().DnsServer;

        return new AdvancedProxySettings(
            config.EnableUdp,
            config.IncludeChildProcesses,
            config.BypassLan,
            dnsHost,
            _appState.Settings.Routing.AutoStart);
    }

    public static AdvancedProxySettings GetDefaultAdvancedProxySettings()
    {
        var defaults = new RoutingOptions();
        return new AdvancedProxySettings(
            defaults.EnableUdp,
            defaults.IncludeChildProcesses,
            defaults.BypassLan,
            defaults.DnsServer,
            new RoutingPreferences().AutoStart);
    }

    public async Task SaveAdvancedProxySettingsAsync(AdvancedProxySettings settings)
    {
        if (!CanBrowseApplications)
            throw new InvalidOperationException("页面加载或退出期间不能修改分流设置。");

        if (!TryNormalizeDnsEndpoint(settings.DnsHost, out var normalizedDnsHost))
            throw new ArgumentException("DNS 服务器格式无效，请输入 IP:端口，例如 1.1.1.1:53。IPv6 请使用 [地址]:端口。");

        var config = _appState.Settings.Routing.Advanced;
        if (!CanCommitConfiguration && (settings.EnableUdp != config.EnableUdp ||
            settings.IncludeChildProcesses != config.IncludeChildProcesses ||
            settings.BypassLan != config.BypassLan || normalizedDnsHost != config.DnsServer))
            throw new InvalidOperationException("请先停止分流，再修改流量选项。");

        var previousAutoStart = _appState.Settings.Routing.AutoStart;
        var previousUdp = config.EnableUdp;
        var previousParent = config.IncludeChildProcesses;
        var previousBypassLan = config.BypassLan;
        var previousDnsHost = config.DnsServer;

        config.EnableUdp = settings.EnableUdp;
        config.IncludeChildProcesses = settings.IncludeChildProcesses;
        config.BypassLan = settings.BypassLan;
        config.DnsServer = normalizedDnsHost;
        _appState.Settings.Routing.AutoStart = settings.AutoStart;

        try
        {
            await _settingsStore.SaveOrThrowAsync();
            Serilog.Log.Information(
                "Advanced proxy settings saved: UDP {EnableUdp}, child processes {IncludeChildProcesses}, bypass LAN {BypassLan}, DNS {DnsHost}",
                settings.EnableUdp,
                settings.IncludeChildProcesses,
                settings.BypassLan,
                normalizedDnsHost);
        }
        catch
        {
            config.EnableUdp = previousUdp;
            config.IncludeChildProcesses = previousParent;
            config.BypassLan = previousBypassLan;
            config.DnsServer = previousDnsHost;
            _appState.Settings.Routing.AutoStart = previousAutoStart;
            throw;
        }
    }

    private static bool TryNormalizeDnsEndpoint(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var candidate = value.Trim();
        IPEndPoint endpoint;
        if (IPAddress.TryParse(candidate, out var address))
        {
            endpoint = new IPEndPoint(address, 53);
        }
        else
        {
            if (!IPEndPoint.TryParse(candidate, out var parsedEndpoint) || parsedEndpoint == null)
                return false;

            endpoint = parsedEndpoint;
            if (endpoint.Port == 0)
                endpoint.Port = 53;
        }

        if (endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6 && endpoint.Address.ScopeId != 0)
            return false;

        normalized = endpoint.ToString();
        return true;
    }

    public void InitializeShell()
    {
        if (_shellInitialized)
            return;

        _shellInitialized = true;
        _isInitializing = true;
        IsHomeLoading = true;

        var settings = _appState.Settings;
        SelectedProxyProtocol = Socks5Protocol;
        ProxyHost = string.IsNullOrWhiteSpace(settings.Routing.ProxyHost) ? "127.0.0.1" : settings.Routing.ProxyHost.Trim();
        ProxyPort = string.IsNullOrWhiteSpace(settings.Routing.ProxyPort) ? "10808" : settings.Routing.ProxyPort.Trim();

        _allApps = [];
        _applicationRows.Clear();
        FilteredApps.Clear();
        ProcessGroups.Clear();
        _explicitlyRemovedSourceKeys.Clear();
    }

    public Task InitializeAsync()
    {
        InitializeShell();
        lock (_initializationSync)
            return _initializationTask ??= InitializeCoreAsync();
    }

    private async Task InitializeCoreAsync()
    {
        try
        {
            var snapshot = CaptureInitializationSnapshot();
            var apps = await _appDiscovery.DiscoverInstalledAppsAsync();
            var result = await Task.Run(() => BuildInitializationResult(apps, snapshot));

            _allApps = result.Apps;
            FilteredApps.Clear();
            ProcessGroups.Clear();
            foreach (var group in result.ProcessGroups)
                ProcessGroups.Add(group);

            ApplyApplicationRuleChanges(result.Changes);
            ApplyFilter();
            _homeInitializationSucceeded = true;
            HomeLoadError = string.Empty;
            if (result.Changes.HasChanges || _allApps.Any(NeedsSelectionMetadata))
                await SaveSelectionAsync();
        }
        catch (Exception e)
        {
            Serilog.Log.Error(e, "Failed to initialize the home page");
            _homeInitializationSucceeded = false;
            _allApps = [];
            _applicationRows.Clear();
            FilteredApps.Clear();
            ProcessGroups.Clear();
            HomeLoadError = "应用列表加载失败，请检查系统权限后重试";
            _routingManager.StatusText = HomeLoadError;
        }
        finally
        {
            _isInitializing = false;
            IsHomeLoading = false;
        }
    }

    private HomeInitializationSnapshot CaptureInitializationSnapshot()
    {
        var settings = _appState.Settings;
        var savedPaths = new HashSet<string>(
            settings.Routing.ApplicationDirectories.Select(NormalizePath),
            StringComparer.OrdinalIgnoreCase);
        var manualTargets = new Dictionary<string, List<string>?>(settings.Routing.ManualApplicationTargets,
            StringComparer.OrdinalIgnoreCase);
        var identities = settings.Routing.SelectedApplicationIdentities.ToDictionary(pair => pair.Key,
            pair => pair.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        var executableNames = new Dictionary<string, string>(settings.Routing.SelectedApplicationExecutableNames,
            StringComparer.OrdinalIgnoreCase);
        return new HomeInitializationSnapshot(savedPaths, CopySavedGroups(settings.Routing.ProcessGroups),
            manualTargets, identities, executableNames, new(settings.Routing.ApplicationLaunch,
                StringComparer.OrdinalIgnoreCase));
    }

    private bool NeedsSelectionMetadata(InstalledApp app)
    {
        if (!app.IsSelected)
            return false;

        var routing = _appState.Settings.Routing;
        var path = NormalizePath(app.InstallPath);
        var savedIdentities = routing.SelectedApplicationIdentities.GetValueOrDefault(path) ?? [];
        var executableName = Path.GetFileName(GetDeclaredExecutablePath(app));
        return !app.IdentityKeys.IsSubsetOf(savedIdentities) ||
               (executableName != null && !executableName.Equals(
                   routing.SelectedApplicationExecutableNames.GetValueOrDefault(path), StringComparison.OrdinalIgnoreCase));
    }

    private static HomeInitializationResult BuildInitializationResult(
        List<InstalledApp> apps,
        HomeInitializationSnapshot snapshot)
    {
        var groups = new List<ProcessGroup>();
        foreach (var app in apps)
        {
            if (!snapshot.SavedPaths.Contains(NormalizePath(app.InstallPath)))
                continue;

            app.IsSelected = true;
            var sourceKey = CreateAppSourceKey(app.InstallPath);
            var group = new ProcessGroup { GroupName = app.Name, SourceKey = sourceKey };
            var persistedPaths = snapshot.SavedGroups.GetValueOrDefault(sourceKey);
            if (persistedPaths != null)
            {
                RestorePathsInto(persistedPaths, group);
            }
            else
            {
                RestoreDiscoveredPathsInto(app.InstallPath, group);
            }

            if (group.Processes.Count > 0)
                groups.Add(group);
            else
                app.IsSelected = false;
        }

        foreach (var (sourceKey, fixedExecutables) in snapshot.ManualTargets)
        {
            if (!snapshot.SavedGroups.TryGetValue(sourceKey, out var processPaths))
                continue;

            var (kind, path) = GetTargetLocation(sourceKey);
            var group = new ProcessGroup
            {
                GroupName = GetTargetName(path),
                SourceKey = sourceKey
            };
            var directory = snapshot.ApplicationLaunch.GetValueOrDefault(sourceKey)?.RoutingDirectory;
            IEnumerable<string> exactPaths = kind == ApplicationTargetKind.Executable
                ? EnumerateManualApplicationExecutables(path, directory, CancellationToken.None)
                : fixedExecutables ?? processPaths;
            RestorePathsInto(exactPaths, group);
            if (group.Processes.Count > 0)
                groups.Add(group);
        }

        return new HomeInitializationResult(apps, groups, ReconcileApplicationRules(apps, snapshot));
    }

    private static void RestoreDiscoveredPathsInto(string installPath, ProcessGroup group)
    {
        try
        {
            foreach (var exe in EnumerateExesSafe(installPath, recursive: true))
                group.Processes.Add(new ProcessEntry { FullPath = exe });
        }
        catch (Exception e) when (e is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
        {
        }
    }

    public void Dispose()
    {
        _routingManager.PropertyChanged -= RoutingManager_PropertyChanged;
        _routingManager.RuleDownloadRatesUpdated -= UpdateRuleDownloadRates;
        RequestCancellation(_applicationSelectionCts);
        RequestCancellation(_applicationPreviewCancellation);
        _applicationPreviewCancellation.Dispose();
        RequestCancellation(_saveCts);
        DisposeApplicationLaunchMonitor();
    }

    public async Task SaveSettingsAsync()
    {
        await InitializeAsync();
        if (_homeInitializationSucceeded)
            await SaveSelectionAsync(throwOnFailure: true);
    }

    [RelayCommand(CanExecute = nameof(CanRetryHomeLoad))]
    private async Task RetryHomeLoadAsync()
    {
        lock (_initializationSync)
        {
            if (IsHomeLoading || _homeInitializationSucceeded)
                return;

            _initializationTask = null;
        }

        HomeLoadError = string.Empty;
        IsHomeLoading = true;
        await InitializeAsync();
    }

    public void BeginShutdown()
    {
        if (_isShuttingDown)
            return;

        _isShuttingDown = true;
        StopApplicationLaunchSession();
        UpdateApplicationLaunchMonitor();
        RequestCancellation(_appRefreshCts);
        RequestCancellation(_applicationSelectionCts);
        RequestCancellation(_applicationPreviewCancellation);
        RequestCancellation(_saveCts);
        OnPropertyChanged(nameof(CanStartStop));
        OnPropertyChanged(nameof(CanEditConfiguration));
        StartStopCommand.NotifyCanExecuteChanged();
        NotifyBrowsingStateChanged();
    }

    public void ResumeAfterFailedShutdown()
    {
        if (!_isShuttingDown)
            return;

        _isShuttingDown = false;
        _applicationPreviewCancellation.Dispose();
        _applicationPreviewCancellation = new();
        if (CurrentState == RoutingState.Running)
            BeginApplicationLaunchSession(launchAutomatically: false);
        UpdateApplicationLaunchMonitor();
        OnPropertyChanged(nameof(CanStartStop));
        OnPropertyChanged(nameof(CanEditConfiguration));
        StartStopCommand.NotifyCanExecuteChanged();
        NotifyBrowsingStateChanged();
    }

    // The operation is captured on the UI context and is only awaited asynchronously
    // during shutdown; no caller blocks synchronously on this task.
#pragma warning disable VSTHRD003
    public Task WaitForActiveOperationAsync()
    {
        lock (_operationSync)
            return Task.WhenAll([_activeOperation, .. _backgroundOperations]);
    }
#pragma warning restore VSTHRD003

    partial void OnIsHomeLoadingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsHomeLoaded));
        OnPropertyChanged(nameof(HomeLoadingVisibility));
        OnPropertyChanged(nameof(HomeErrorVisibility));
        OnPropertyChanged(nameof(CanRetryHomeLoad));
        OnPropertyChanged(nameof(CanStartStop));
        OnPropertyChanged(nameof(CanEditConfiguration));
        StartStopCommand.NotifyCanExecuteChanged();
        RetryHomeLoadCommand.NotifyCanExecuteChanged();
        NotifyBrowsingStateChanged();
    }

    partial void OnHomeLoadErrorChanged(string value)
    {
        OnPropertyChanged(nameof(HomeErrorVisibility));
    }

    partial void OnIsRefreshingAppsChanged(bool value)
    {
        OnPropertyChanged(nameof(RefreshAppsButtonText));
        OnPropertyChanged(nameof(CanEditConfiguration));
        NotifyBrowsingStateChanged();
    }

    private void NotifyBrowsingStateChanged()
    {
        OnPropertyChanged(nameof(CanBrowseApplications));
        OnPropertyChanged(nameof(CanRefreshApps));
        RefreshAppsCommand.NotifyCanExecuteChanged();
        AddApplicationFileCommand.NotifyCanExecuteChanged();
        AddExeToGroupCommand.NotifyCanExecuteChanged();
        UpdateRuleEditState();
    }

    private void UpdateRuleEditState()
    {
        var editable = CanEditConfiguration;
        var canChangeWhileRunning = CanChangeApplicationListWhileRunning;
        foreach (var row in _applicationRows.Values)
        {
            row.IsEditable = editable;
            row.CanChangeWhileRunning = canChangeWhileRunning;
            UpdateApplicationLaunchAvailability(row);
        }
        foreach (var group in ProcessGroups)
            group.IsEditable = editable;
    }

    [RelayCommand(CanExecute = nameof(CanRefreshApps))]
    private Task RefreshAppsAsync() => TrackBackgroundOperationAsync(RefreshAppsCoreAsync());

    private async Task RefreshAppsCoreAsync()
    {
        if (!CanRefreshApps)
            return;

        using var cancellation = new CancellationTokenSource();
        _appRefreshCts = cancellation;
        IsRefreshingApps = true;
        ApplicationSelectionStatusText = "正在刷新应用列表…";
        try
        {
            var apps = await _appDiscovery.DiscoverInstalledAppsAsync(cancellation.Token);
            if (_isShuttingDown || cancellation.IsCancellationRequested)
                return;

            var snapshot = CaptureInitializationSnapshot();
            var reconciledInstalledApps = CanCommitConfiguration;
            var changes = await Task.Run(
                () => ReconcileApplicationRules(apps, snapshot, reconciledInstalledApps, cancellation.Token),
                cancellation.Token);
            if (!reconciledInstalledApps && CanCommitConfiguration)
            {
                reconciledInstalledApps = true;
                changes = await Task.Run(() => ReconcileApplicationRules(apps, snapshot, token: cancellation.Token),
                    cancellation.Token);
            }
            if (_isShuttingDown || cancellation.IsCancellationRequested)
                return;

            var selectedSources = ProcessGroups.Select(group => group.SourceKey)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var app in apps)
                app.IsSelected = selectedSources.Contains(CreateAppSourceKey(app.InstallPath));
            _allApps = apps;
            _reconcileAfterStop = !reconciledInstalledApps || !CanCommitConfiguration;
            if (_reconcileAfterStop)
            {
                // Only unused manual entries can disappear during a live session.
                var unused = changes.RemovedSourceKeys.Where(sourceKey =>
                        snapshot.ManualTargets.ContainsKey(sourceKey) && !selectedSources.Contains(sourceKey) &&
                        (snapshot.SavedGroups.GetValueOrDefault(sourceKey)?.Count ?? 0) == 0)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                changes = new ApplicationRuleChanges([], unused, new(StringComparer.OrdinalIgnoreCase));
            }
            if (changes.HasChanges)
            {
                ApplyApplicationRuleChanges(changes);
                await SaveSelectionAsync();
            }
            ApplyFilter();
            ApplicationSelectionStatusText = $"应用列表已刷新 · {apps.Count} 个应用";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Serilog.Log.Error(exception, "Failed to refresh installed applications");
            ApplicationSelectionStatusText = "刷新失败，已保留原应用列表，请重试";
        }
        finally
        {
            _appRefreshCts = null;
            IsRefreshingApps = false;
        }
    }

    private void OnApplicationSelectionUpdateStateChanged()
    {
        OnPropertyChanged(nameof(CanStartStop));
        OnPropertyChanged(nameof(CanEditConfiguration));
        StartStopCommand.NotifyCanExecuteChanged();
        NotifyBrowsingStateChanged();
    }

    partial void OnProxyHostChanged(string value)
    {
        if (!_isInitializing)
            _ = SaveSelectionWithDebounceAsync();
    }

    partial void OnProxyPortChanged(string value)
    {
        if (!_isInitializing)
            _ = SaveSelectionWithDebounceAsync();
    }

    public void ClearSelection()
    {
        if (!CanEditConfiguration)
            return;

        RequestCancellation(_applicationSelectionCts);
        foreach (var app in _allApps)
            app.IsSelected = false;
        foreach (var row in _applicationRows.Values)
            row.SelectionMessage = string.Empty;

        ProcessGroups.Clear();
        var settings = _appState.Settings;
        _explicitlyRemovedSourceKeys.UnionWith(settings.Routing.ProcessGroups.Keys);
        settings.Routing.ApplicationDirectories.Clear();
        settings.Routing.SelectedApplicationIdentities.Clear();
        settings.Routing.SelectedApplicationExecutableNames.Clear();
        settings.Routing.ProcessGroups.Clear();
        ApplicationSelectionStatusText = "已清除勾选";
        ApplyFilter();
        _ = TrackBackgroundOperationAsync(SaveSelectionAsync());
    }

    partial void OnSearchTextChanged(string value)
    {
        ApplyFilter();
    }

    private void RoutingManager_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RoutingManager.CurrentState))
        {
            if (CurrentState != RoutingState.Running)
            {
                StopApplicationLaunchSession();
                foreach (var row in _applicationRows.Values) row.ResetInboundTraffic();
            }
            OnPropertyChanged(nameof(CurrentState));
            OnPropertyChanged(nameof(IsRoutingRunning));
            OnPropertyChanged(nameof(RoutingButtonText));
            OnPropertyChanged(nameof(RoutingButtonGlyph));
            OnPropertyChanged(nameof(RoutingStatusBrush));
            OnPropertyChanged(nameof(RunningApplicationSelectionVisibility));
            OnPropertyChanged(nameof(CanStartStop));
            OnPropertyChanged(nameof(CanEditConfiguration));
            StartStopCommand.NotifyCanExecuteChanged();
            NotifyBrowsingStateChanged();
        }
        else if (e.PropertyName == nameof(RoutingManager.StatusText))
        {
            OnPropertyChanged(nameof(StatusText));
        }
        else if (e.PropertyName == nameof(RoutingManager.CanStartStop))
        {
            OnPropertyChanged(nameof(CanStartStop));
            StartStopCommand.NotifyCanExecuteChanged();
        }
        else if (e.PropertyName == nameof(RoutingManager.CurrentProcessNames))
        {
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private void UpdateRuleDownloadRates(IReadOnlyDictionary<string, double> rates)
    {
        foreach (var row in _applicationRows.Values)
        {
            if (row.RuleGroup is not { } group) continue;
            var total = group.Processes.Where(process => process.IsSelected)
                .Select(process => process.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Sum(path => rates.GetValueOrDefault(path));
            row.SampleInboundTraffic(total);
        }
    }

    private void ApplyFilter(string? addedSourceKey = null)
    {
        var groups = ProcessGroups.ToLookup(group => group.SourceKey, StringComparer.OrdinalIgnoreCase);
        var rows = new Dictionary<string, ApplicationListItem>(StringComparer.OrdinalIgnoreCase);
        var editable = CanEditConfiguration;
        var canChangeWhileRunning = CanChangeApplicationListWhileRunning;

        void AddRow(string sourceKey, string name, string path, ApplicationTargetKind kind,
            InstalledApp? installedApp = null, IReadOnlyList<string>? fixedExecutables = null)
        {
            if (rows.ContainsKey(sourceKey))
                return;

            var row = _applicationRows.GetValueOrDefault(sourceKey);
            if (row == null || !ReferenceEquals(row.InstalledApp, installedApp) ||
                !ReferenceEquals(row.FixedExecutables, fixedExecutables))
                row = new ApplicationListItem(sourceKey, name, path, kind, installedApp, fixedExecutables);

            row.RuleGroup = groups[sourceKey].FirstOrDefault();
            row.IsEditable = editable;
            row.CanChangeWhileRunning = canChangeWhileRunning;
            ConfigureApplicationLaunchRow(row);
            rows.Add(sourceKey, row);
        }

        foreach (var (sourceKey, fixedExecutables) in _appState.Settings.Routing.ManualApplicationTargets)
        {
            var (kind, path) = GetTargetLocation(sourceKey);
            AddRow(sourceKey, GetTargetName(path), path, kind, fixedExecutables: fixedExecutables);
        }

        foreach (var app in _allApps)
        {
            var sourceKey = CreateAppSourceKey(app.InstallPath);
            if (rows.ContainsKey(DirectorySourcePrefix + NormalizePath(app.InstallPath)) && !groups.Contains(sourceKey))
                continue;
            AddRow(sourceKey, app.Name, app.InstallPath, ApplicationTargetKind.InstalledApplication, app);
        }

        foreach (var group in ProcessGroups)
        {
            var (kind, path) = GetTargetLocation(group.SourceKey);
            AddRow(group.SourceKey, group.GroupName, path, kind);
        }

        _applicationRows = rows;
        UpdateApplicationLaunchMonitor();

        var query = SearchText.Trim();
        var visible = rows.Values
            .Where(row => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                          row.InstallPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            // 列表顺序。已勾选 → 手动添加的文件 → 手动添加的文件夹 → 自动发现的应用。
            .OrderBy(row => row switch
            {
                { IsSelected: true } => 0,
                { Kind: ApplicationTargetKind.Executable } => 1,
                { Kind: ApplicationTargetKind.Directory } => 2,
                _ => 3
            })
            .ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.InstallPath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!FilteredApps.SequenceEqual(visible))
        {
            var addedIndex = addedSourceKey is not null && rows.TryGetValue(addedSourceKey, out var addedRow)
                ? Array.IndexOf(visible, addedRow) : -1;
            if (addedIndex >= 0 && FilteredApps.Count + 1 == visible.Length &&
                FilteredApps.SequenceEqual(visible.Where((_, index) => index != addedIndex)))
                FilteredApps.Insert(addedIndex, visible[addedIndex]);
            else
                FilteredApps.ReplaceAll(visible);
            OnPropertyChanged(nameof(ApplicationListEmptyVisibility));
        }
        OnPropertyChanged(nameof(SelectedAppsTitle));
        OnPropertyChanged(nameof(ClearApplicationSelectionVisibility));
    }

    public async Task SetApplicationSelectedAsync(ApplicationListItem row, bool isSelected)
    {
        if (!row.CanToggleSelection || !IsCurrentApplicationRow(row) || row.IsSelected == isSelected)
            return;

        if (isSelected)
            await TrackBackgroundOperationAsync(ScanSelectedApplicationAsync(row, IsRoutingRunning));
        else if (row.RuleGroup is { } group)
            await TrackBackgroundOperationAsync(RemoveSelectedGroupAsync(group));

        await ShowApplicationDetailsAsync(row);
    }

    public Task ShowApplicationDetailsAsync(ApplicationListItem row)
    {
        if (!CanBrowseApplications || !IsCurrentApplicationRow(row) || !row.IsExpanded ||
            row.IsSelected || row.HasPreview || row.IsLoadingPreview)
            return Task.CompletedTask;

        return TrackBackgroundOperationAsync(LoadApplicationDetailsAsync(row, _applicationPreviewCancellation.Token));
    }

    private bool IsCurrentApplicationRow(ApplicationListItem row) =>
        ReferenceEquals(_applicationRows.GetValueOrDefault(row.SourceKey), row);

    private static async Task LoadApplicationDetailsAsync(ApplicationListItem row, CancellationToken cancellationToken)
    {
        var version = row.BeginPreview();
        try
        {
            var (executables, message) = await ReadApplicationExecutablesAsync(row, cancellationToken);
            row.CompletePreview(version, executables, message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            row.CompletePreview(version, null, string.Empty);
        }
        catch (Exception exception)
        {
            Serilog.Log.Error(exception, "Failed to preview executables in {ApplicationPath}", row.InstallPath);
            row.CompletePreview(version, null, "无法读取可执行程序");
        }
    }

    private async Task ScanSelectedApplicationAsync(ApplicationListItem row, bool applyLive)
    {
        var cts = BeginApplicationSelectionUpdate();
        ApplicationSelectionStatusText = string.Empty;
        row.SelectionMessage = "正在读取可执行程序…";

        try
        {
            var (entries, message) = await ReadApplicationExecutablesAsync(row, cts.Token);
            var canCommit = applyLive
                ? CanCommitApplicationSelection && CurrentState == RoutingState.Running
                : CanCommitConfiguration;
            if (!IsCurrentApplicationScan(cts) || !IsCurrentApplicationRow(row) || !canCommit)
            {
                row.SelectionMessage = string.Empty;
                return;
            }

            row.SelectionMessage = message;

            if (entries.Count == 0)
            {
                _routingManager.StatusText = message;
                if (applyLive) ApplicationSelectionStatusText = message;
                return;
            }

            var group = new ProcessGroup
            {
                GroupName = row.Name,
                SourceKey = row.SourceKey
            };
            group.Processes.AddRange(entries);

            if (applyLive)
            {
                ApplicationSelectionStatusText = $"正在为 {row.Name} 启用分流…";
                try
                {
                    await _routingManager.AddApplicationRulesAsync(entries, cts.Token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Serilog.Log.Error(exception, "Failed to update running rules for {ApplicationPath}", row.InstallPath);
                    row.SelectionMessage = $"添加分流规则失败：{exception.Message}";
                    ApplicationSelectionStatusText = row.SelectionMessage;
                    return;
                }
                ApplicationSelectionStatusText = $"已添加 {row.Name} 的分流规则，新建连接将使用此规则";
            }

            ProcessGroups.Add(group);
            if (row.InstalledApp is { } app)
                app.IsSelected = true;
            _explicitlyRemovedSourceKeys.Remove(row.SourceKey);
            if (!applyLive) _routingManager.StatusText = $"已勾选 {row.Name}";
            ApplyFilter();
            var saved = await SaveSelectionAsync();
            if (applyLive && !saved)
                ApplicationSelectionStatusText = $"已添加分流规则 · {ApplicationSelectionStatusText}";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            row.SelectionMessage = string.Empty;
            if (applyLive) ApplicationSelectionStatusText = string.Empty;
        }
        catch (Exception e)
        {
            if (IsCurrentApplicationScan(cts))
            {
                Serilog.Log.Error(e, "Failed to scan application target {ApplicationPath}", row.InstallPath);
                row.SelectionMessage = "无法读取可执行程序";
                _routingManager.StatusText = row.SelectionMessage;
            }
        }
        finally
        {
            await FinishApplicationSelectionUpdateAsync(cts, applyLive);
        }
    }

    private CancellationTokenSource BeginApplicationSelectionUpdate()
    {
        var previous = _applicationSelectionCts;
        var cancellation = new CancellationTokenSource();
        _applicationSelectionCts = cancellation;
        RequestCancellation(previous);
        RequestCancellation(_saveCts);
        IsUpdatingApplicationSelection = true;
        return cancellation;
    }

    private async Task FinishApplicationSelectionUpdateAsync(CancellationTokenSource cancellation, bool applyLive)
    {
        if (ReferenceEquals(cancellation, _applicationSelectionCts))
        {
            _applicationSelectionCts = null;
            IsUpdatingApplicationSelection = false;
        }

        cancellation.Dispose();
        if (applyLive && _reconcileAfterStop && CanCommitConfiguration)
            await RefreshAppsCoreAsync();
    }

    private bool IsCurrentApplicationScan(CancellationTokenSource cts)
    {
        return !cts.IsCancellationRequested &&
               ReferenceEquals(cts, _applicationSelectionCts);
    }

    [RelayCommand(CanExecute = nameof(CanStartStop))]
    private async Task StartStopAsync()
    {
        if (CurrentState is RoutingState.Stopped)
        {
            if (!await StartAsync() && !_isShuttingDown)
                RoutingStartFailed?.Invoke(this, StatusText);
        }
        else if (CurrentState == RoutingState.Running)
        {
            if (!await StopAsync() && !_isShuttingDown)
                RoutingStopFailed?.Invoke(this, StatusText);
        }
    }

    private async Task<bool> StartAsync()
    {
        if (_isStartingRouting)
            return false;

        SetRoutingStartInProgress(true);
        try
        {
            var operation = StartCoreAsync();
            SetActiveOperation(operation);
            return await AwaitTrackedOperationAsync(operation);
        }
        finally
        {
            SetRoutingStartInProgress(false);
        }
    }

    private void SetRoutingStartInProgress(bool value)
    {
        _isStartingRouting = value;
        OnPropertyChanged(nameof(CanStartStop));
        OnPropertyChanged(nameof(CanEditConfiguration));
        StartStopCommand.NotifyCanExecuteChanged();
        NotifyBrowsingStateChanged();
    }

    private async Task<bool> StartCoreAsync()
    {
        try
        {
            await SaveSelectionAsync(throwOnFailure: true);
        }
        catch
        {
            return false;
        }

        if (_isShuttingDown)
            return false;

        var processes = ProcessGroups.SelectMany(g => g.Processes).ToList();
        var started = await _routingManager.StartAsync(ProxyHost, ProxyPort, processes);
        if (started && !_isShuttingDown && CurrentState == RoutingState.Running)
            BeginApplicationLaunchSession();
        return started;
    }

    private Task<bool> StopAsync()
    {
        var operation = StopCoreAsync();
        SetActiveOperation(operation);
        return AwaitTrackedOperationAsync(operation);
    }

    private async Task<bool> StopCoreAsync()
    {
        RequestCancellation(_applicationSelectionCts);
        var stopped = await _routingManager.StopAsync();
        if (stopped && _reconcileAfterStop && CanCommitConfiguration)
            await RefreshAppsCoreAsync();
        return stopped;
    }

    private void SetActiveOperation(Task operation)
    {
        lock (_operationSync)
            _activeOperation = operation;
    }

    private Task TrackBackgroundOperationAsync(Task operation)
    {
        lock (_operationSync)
            _backgroundOperations.Add(operation);

        return AwaitBackgroundOperationAsync(operation);
    }

    private async Task AwaitBackgroundOperationAsync(Task operation)
    {
        try
        {
            await operation;
        }
        finally
        {
            lock (_operationSync)
                _backgroundOperations.Remove(operation);
        }
    }

#pragma warning disable VSTHRD003
    private async Task AwaitTrackedOperationAsync(Task operation)
    {
        try
        {
            await operation;
        }
        finally
        {
            ClearActiveOperation(operation);
        }
    }

    private async Task<T> AwaitTrackedOperationAsync<T>(Task<T> operation)
    {
        try
        {
            return await operation;
        }
        finally
        {
            ClearActiveOperation(operation);
        }
    }
#pragma warning restore VSTHRD003

    private void ClearActiveOperation(Task operation)
    {
        lock (_operationSync)
        {
            if (ReferenceEquals(_activeOperation, operation))
                _activeOperation = Task.CompletedTask;
        }
    }

    public async Task<bool> StartIfConfiguredAsync()
    {
        await InitializeAsync();
        if (!_homeInitializationSucceeded || !_appState.Settings.Routing.AutoStart)
            return false;

        return await StartAsync();
    }

    [RelayCommand(CanExecute = nameof(CanAddApplicationFile))]
    private async Task AddApplicationFileAsync()
    {
        if (!CanAddApplicationFile)
            return;

        var path = await PickExecutableAsync("选择应用的 EXE");
        if (path != null)
            await AddApplicationExecutableAsync(path);
    }

    public Task AddApplicationDirectoryAsync(string path) =>
        TrackBackgroundOperationAsync(AddApplicationTargetAsync(path, ApplicationTargetKind.Directory));

    public Task AddApplicationExecutableAsync(string path) =>
        TrackBackgroundOperationAsync(AddApplicationTargetAsync(path, ApplicationTargetKind.Executable));

    private async Task AddApplicationTargetAsync(string path, ApplicationTargetKind kind)
    {
        var isDirectory = kind == ApplicationTargetKind.Directory;
        if (isDirectory ? !CanEditConfiguration : !CanAddApplicationFile)
            return;

        if (!Path.IsPathFullyQualified(path) ||
            (!isDirectory && !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)))
        {
            ApplicationSelectionStatusText = isDirectory ? "请选择有效的文件夹" : "请选择 EXE 文件";
            return;
        }

        var normalizedPath = NormalizePath(path);
        var sourceKey = (isDirectory ? DirectorySourcePrefix : FileSourcePrefix) + normalizedPath;
        var exists = await Task.Run(() => isDirectory ? Directory.Exists(normalizedPath) : File.Exists(normalizedPath));
        if (isDirectory ? !CanEditConfiguration : !CanAddApplicationFile)
            return;
        if (!exists)
        {
            ApplicationSelectionStatusText = isDirectory ? "无法访问所选文件夹" : "找不到所选 EXE";
            return;
        }

        var manualTargets = _appState.Settings.Routing.ManualApplicationTargets;
        if ((isDirectory && _applicationRows.ContainsKey(CreateAppSourceKey(normalizedPath))) ||
            !manualTargets.TryAdd(sourceKey, null))
        {
            ApplicationSelectionStatusText = $"{GetTargetName(normalizedPath)} 已在列表中";
            return;
        }

        ApplicationSelectionStatusText = $"已添加 {GetTargetName(normalizedPath)}";
        ApplyFilter(addedSourceKey: sourceKey);
        await SaveSelectionAsync();
    }

    public Task RemoveApplicationEntryAsync(ApplicationListItem row)
    {
        if (!row.CanRemove || !IsCurrentApplicationRow(row))
            return Task.CompletedTask;

        return TrackBackgroundOperationAsync(RemoveApplicationEntryCoreAsync(row, IsRoutingRunning));
    }

    private async Task RemoveApplicationEntryCoreAsync(ApplicationListItem row, bool applyLive)
    {
        var cancellation = BeginApplicationSelectionUpdate();
        try
        {
            var group = row.RuleGroup;
            if (applyLive && group is not null)
            {
                var retainedPaths = ProcessGroups.Where(other => !ReferenceEquals(other, group))
                    .SelectMany(other => other.Processes).Where(process => process.IsSelected)
                    .Select(process => NormalizePath(process.FullPath));
                var removedPaths = group.Processes.Where(process => process.IsSelected)
                    .Select(process => NormalizePath(process.FullPath))
                    .Except(retainedPaths, StringComparer.OrdinalIgnoreCase).ToArray();
                if (removedPaths.Length > 0)
                {
                    ApplicationSelectionStatusText = $"正在移除 {row.Name} 的分流规则…";
                    await _routingManager.RemoveApplicationRulesAsync(removedPaths, cancellation.Token);
                }
            }

            _appState.Settings.Routing.ManualApplicationTargets.Remove(row.SourceKey);
            _appState.Settings.Routing.ApplicationLaunch.Remove(row.SourceKey);
            _explicitlyRemovedSourceKeys.Add(row.SourceKey);
            if (group is not null)
                ProcessGroups.Remove(group);

            ApplicationSelectionStatusText = $"已移除 {row.Name}";
            ApplyFilter();
            if (!await SaveSelectionAsync() && applyLive)
                ApplicationSelectionStatusText = $"已移除 {row.Name} · {ApplicationSelectionStatusText}";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            ApplicationSelectionStatusText = string.Empty;
        }
        catch (Exception exception)
        {
            Serilog.Log.Error(exception, "Failed to remove routing application {ApplicationPath}", row.InstallPath);
            ApplicationSelectionStatusText = $"移除 {row.Name} 失败：{exception.Message}";
        }
        finally
        {
            await FinishApplicationSelectionUpdateAsync(cancellation, applyLive);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditConfiguration))]
    private async Task AddExeToGroupAsync(ProcessGroup group)
    {
        if (!CanEditConfiguration || !group.SourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase) ||
            !ProcessGroups.Contains(group))
            return;

        var path = await PickExecutableAsync();
        if (path == null || !CanEditConfiguration || !ProcessGroups.Contains(group))
            return;

        if (group.Processes.All(p => !p.FullPath.Equals(path, StringComparison.OrdinalIgnoreCase)))
            group.Processes.Add(new ProcessEntry { FullPath = path });

        _explicitlyRemovedSourceKeys.Remove(group.SourceKey);
        ApplyFilter();
        await SaveSelectionAsync();
    }

    private static async Task<string?> PickExecutableAsync(string? title = null)
    {
        var picker = new FileOpenPicker(App.MainWindow.AppWindow.Id);
        if (title is not null)
            picker.CommitButtonText = title;
        picker.FileTypeFilter.Add(".exe");
        var file = await picker.PickSingleFileAsync();
        return file?.Path;
    }

    private async Task RemoveSelectedGroupAsync(ProcessGroup group)
    {
        if (!ProcessGroups.Remove(group))
            return;

        _explicitlyRemovedSourceKeys.Add(group.SourceKey);
        if (group.SourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var app in _allApps.Where(app =>
                         CreateAppSourceKey(app.InstallPath).Equals(group.SourceKey, StringComparison.OrdinalIgnoreCase)))
                app.IsSelected = false;
        }

        _routingManager.StatusText = $"已取消勾选 {group.GroupName}";
        ApplicationSelectionStatusText = string.Empty;
        ApplyFilter();
        await SaveSelectionAsync();
    }

    private static IEnumerable<string> EnumerateExesSafe(
        string root,
        bool recursive,
        CancellationToken cancellationToken = default)
    {
        if (!TryGetSafeDirectoryAttributes(root, out var rootAttributes) ||
            rootAttributes.HasFlag(FileAttributes.ReparsePoint))
            yield break;

        var dirs = new Queue<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        dirs.Enqueue(root);

        while (dirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dir = dirs.Dequeue();
            var normalizedDirectory = NormalizePath(dir);
            if (!visited.Add(normalizedDirectory) ||
                !TryGetSafeDirectoryAttributes(dir, out var attributes) ||
                attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;

            foreach (var file in MaterializeDirectoryEntriesSafely(
                         () => Directory.EnumerateFiles(dir, "*.exe"),
                         cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return file;
            }

            if (!recursive)
                continue;

            foreach (var subDirectory in MaterializeDirectoryEntriesSafely(
                         () => Directory.EnumerateDirectories(dir),
                         cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (TryGetSafeDirectoryAttributes(subDirectory, out var subDirectoryAttributes) &&
                    !subDirectoryAttributes.HasFlag(FileAttributes.ReparsePoint))
                    dirs.Enqueue(subDirectory);
            }
        }
    }

    private static List<string> MaterializeDirectoryEntriesSafely(
        Func<IEnumerable<string>> entryFactory,
        CancellationToken cancellationToken)
    {
        var entries = new List<string>();
        try
        {
            using var enumerator = entryFactory().GetEnumerator();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!enumerator.MoveNext())
                    break;

                entries.Add(enumerator.Current);
            }
        }
        catch (Exception e) when (IsSkippableFileSystemException(e))
        {
            // A directory can disappear or become inaccessible between discovery
            // and MoveNext. Keep the entries already read and continue elsewhere.
        }

        return entries;
    }

    private static bool TryGetSafeDirectoryAttributes(string path, out FileAttributes attributes)
    {
        try
        {
            attributes = File.GetAttributes(path);
            return attributes.HasFlag(FileAttributes.Directory);
        }
        catch (Exception e) when (IsSkippableFileSystemException(e))
        {
            attributes = default;
            return false;
        }
    }

    private static bool IsSkippableFileSystemException(Exception exception)
    {
        return exception is UnauthorizedAccessException or
            DirectoryNotFoundException or
            IOException or
            SecurityException;
    }

    private async Task<bool> SaveSelectionAsync(bool throwOnFailure = false)
    {
        var settings = _appState.Settings;
        settings.Routing.ProxyHost = ProxyHost;
        settings.Routing.ProxyPort = ProxyPort;

        // Discovery reconciles moves and confirmed deletions before saving.
        // An unresolved selection can still have a saved, temporarily inaccessible EXE.
        settings.Routing.ApplicationDirectories = settings.Routing.ApplicationDirectories
            .Where(path => !_explicitlyRemovedSourceKeys.Contains(CreateAppSourceKey(path)))
            .Concat(_allApps.Where(app => app.IsSelected).Select(app => app.InstallPath))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var selectedDirectories = settings.Routing.ApplicationDirectories.Select(NormalizePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var identities = settings.Routing.SelectedApplicationIdentities;
        foreach (var oldPath in identities.Keys.Where(path => !selectedDirectories.Contains(path)).ToArray())
            identities.Remove(oldPath);
        var executableNames = settings.Routing.SelectedApplicationExecutableNames;
        foreach (var oldPath in executableNames.Keys.Where(path => !selectedDirectories.Contains(path)).ToArray())
            executableNames.Remove(oldPath);
        foreach (var app in _allApps.Where(app => app.IsSelected))
        {
            var appPath = NormalizePath(app.InstallPath);
            if (app.IdentityKeys.Count > 0)
            {
                var saved = identities.GetValueOrDefault(appPath) ?? [];
                identities[appPath] = saved.Concat(app.IdentityKeys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            if (Path.GetFileName(GetDeclaredExecutablePath(app)) is { } executableName)
                executableNames[appPath] = executableName;
        }

        var persistedGroups = CopySavedGroups(settings.Routing.ProcessGroups);
        foreach (var sourceKey in _explicitlyRemovedSourceKeys)
            persistedGroups.Remove(sourceKey);

        foreach (var group in ProcessGroups.Where(group => !string.IsNullOrWhiteSpace(group.SourceKey)))
        {
            var selectedPaths = group.Processes
                .Where(process => process.IsSelected && File.Exists(process.FullPath))
                .Select(process => process.FullPath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (persistedGroups.TryGetValue(group.SourceKey, out var previouslySavedPaths))
            {
                selectedPaths = selectedPaths
                    .Concat(previouslySavedPaths.Where(path => !File.Exists(path)))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (selectedPaths.Count == 0)
                persistedGroups.Remove(group.SourceKey);
            else
                persistedGroups[group.SourceKey] = selectedPaths;
        }

        settings.Routing.ProcessGroups = persistedGroups;

        try
        {
            await _settingsStore.SaveOrThrowAsync();
            return true;
        }
        catch (Exception exception)
        {
            Serilog.Log.Error(exception, "Failed to save NPP proxy configuration");
            var status = $"保存设置失败：{exception.GetBaseException().Message}";
            ApplicationSelectionStatusText = status;
            _routingManager.StatusText = status;
            if (throwOnFailure)
                throw;

            return false;
        }
    }

    private async Task SaveSelectionWithDebounceAsync()
    {
        RequestCancellation(_saveCts);
        var cts = new CancellationTokenSource();
        _saveCts = cts;

        try
        {
            await Task.Delay(500, cts.Token);
            await SaveSelectionAsync();
        }
        catch (TaskCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(cts, _saveCts))
                _saveCts = null;

            cts.Dispose();
        }
    }

    private static Task<(List<ProcessEntry> Executables, string Message)> ReadApplicationExecutablesAsync(
        ApplicationListItem row, CancellationToken cancellationToken)
    {
        return Task.Run<(List<ProcessEntry>, string)>(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (row.Kind == ApplicationTargetKind.Executable)
            {
                var manualEntries = CreateProcessEntries(EnumerateManualApplicationExecutables(
                    row.InstallPath, row.RoutingDirectory, cancellationToken));
                return (manualEntries, manualEntries.Count == 0 ? "找不到此 EXE" : string.Empty);
            }

            if (row.FixedExecutables == null && !Directory.Exists(row.InstallPath))
                return ([], "无法访问此文件夹");

            IEnumerable<string> paths = row.FixedExecutables != null
                ? row.FixedExecutables.Where(path =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return File.Exists(path);
                })
                : EnumerateExesSafe(row.InstallPath, recursive: true, cancellationToken);
            var entries = CreateProcessEntries(paths);
            return (entries, entries.Count == 0 ? "未找到可执行程序" : string.Empty);
        }, cancellationToken);
    }

    private static void RequestCancellation(CancellationTokenSource? source)
    {
        if (source == null || source.IsCancellationRequested)
            return;

#pragma warning disable VSTHRD103
        source.Cancel();
#pragma warning restore VSTHRD103
    }

    private static string CreateAppSourceKey(string installPath) => AppSourcePrefix + NormalizePath(installPath);

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return path.Trim();
        }
    }

    private static (ApplicationTargetKind Kind, string Path) GetTargetLocation(string sourceKey)
    {
        if (sourceKey.StartsWith(DirectorySourcePrefix, StringComparison.OrdinalIgnoreCase))
            return (ApplicationTargetKind.Directory, sourceKey[DirectorySourcePrefix.Length..]);
        if (sourceKey.StartsWith(FileSourcePrefix, StringComparison.OrdinalIgnoreCase))
            return (ApplicationTargetKind.Executable, sourceKey[FileSourcePrefix.Length..]);
        return (ApplicationTargetKind.InstalledApplication,
            sourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase)
                ? sourceKey[AppSourcePrefix.Length..] : sourceKey);
    }

    private static string GetTargetName(string path)
    {
        var name = Path.GetFileName(path);
        return string.IsNullOrWhiteSpace(name) ? path : name;
    }

    private static Dictionary<string, List<string>> CopySavedGroups(Dictionary<string, List<string>> groups)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, paths) in groups)
        {
            var (kind, path) = GetTargetLocation(sourceKey);
            // Older source keys could drop the separator on a drive root.
            if (kind != ApplicationTargetKind.Executable && path.Length == 2 && path[1] == ':')
                path += Path.DirectorySeparatorChar;
            var key = kind switch
            {
                ApplicationTargetKind.Directory => DirectorySourcePrefix + NormalizePath(path),
                ApplicationTargetKind.Executable => FileSourcePrefix + NormalizePath(path),
                _ when sourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase) => CreateAppSourceKey(path),
                _ => sourceKey
            };
            if (result.TryGetValue(key, out var existing))
                existing.AddRange(paths.Where(path => !existing.Contains(path, StringComparer.OrdinalIgnoreCase)));
            else
                result.Add(key, [.. paths]);
        }

        return result;
    }

    private static void RestorePathsInto(IEnumerable<string> paths, ProcessGroup group)
    {
        foreach (var path in paths
                     .Where(File.Exists)
                     .Distinct(StringComparer.OrdinalIgnoreCase)
                     .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            group.Processes.Add(new ProcessEntry { FullPath = path });
        }
    }

    private sealed record HomeInitializationSnapshot(
        HashSet<string> SavedPaths,
        Dictionary<string, List<string>> SavedGroups,
        Dictionary<string, List<string>?> ManualTargets,
        Dictionary<string, List<string>> ApplicationIdentities,
        Dictionary<string, string> ApplicationExecutableNames,
        Dictionary<string, ApplicationLaunchPreferences> ApplicationLaunch);

    private sealed record HomeInitializationResult(
        List<InstalledApp> Apps,
        List<ProcessGroup> ProcessGroups,
        ApplicationRuleChanges Changes);

    public sealed record AdvancedProxySettings(
        bool EnableUdp,
        bool IncludeChildProcesses,
        bool BypassLan,
        string DnsHost,
        bool AutoStart);
}
