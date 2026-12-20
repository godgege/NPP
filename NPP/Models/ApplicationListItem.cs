using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using NPP.Routing;
using NPP.Services;
using Windows.Foundation;

namespace NPP.Models;

public sealed record ApplicationRulePath(ApplicationListItem Row, string Path, bool IsDirectory, bool CanRemove)
{
    public string Label => IsDirectory ? "目录" : "精确 EXE";
    public Visibility RemoveVisibility => CanRemove ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class ApplicationListItem(
    string sourceKey, string name, string installPath, ApplicationTargetKind kind,
    InstalledApp? installedApp = null, IReadOnlyList<string>? fixedExecutables = null) : ObservableObject
{
    private const int InboundSampleLimit = 60;
    private Queue<double>? _inboundSamples;
    private List<Point>? _inboundPoints;
    private string _inboundRate = "0 B/s";
    private IReadOnlyList<ProcessEntry>? _previewExecutables;
    private string _previewMessage = string.Empty;
    private int _previewVersion;
    private string _selectionMessage = string.Empty;
    private bool _isExpanded;
    private bool _isEditable;
    private bool _canChangeWhileRunning;
    private ProcessGroup? _ruleGroup;
    private bool _isApplicationRunning;
    private bool _isLaunchInProgress;
    private bool _canManageLaunch;
    private bool _canRunLaunchAction;
    private ApplicationLaunchPreferences _launchPreferences = new();
    private ApplicationLaunchTarget? _launchTarget;
    private bool? _requestedLightBackground;
    private ImageSource? _icon;

    public string SourceKey { get; } = sourceKey;
    public string Name { get; } = name;
    public string InstallPath { get; } = installPath;
    public ApplicationTargetKind Kind { get; } = kind;
    public string Initial => InstalledApp?.Initial ?? (Name.Length == 0 ? "?" : Name[..1].ToUpperInvariant());
    public ImageSource? Icon => _icon;
    public Visibility IconPlaceholderVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    public bool IsManualEntry => Kind != ApplicationTargetKind.InstalledApplication;
    public Visibility RemoveVisibility => IsManualEntry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility InitialVisibility => Kind == ApplicationTargetKind.InstalledApplication
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FolderIconVisibility => Kind == ApplicationTargetKind.Directory
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExecutableIconFallbackVisibility => Kind == ApplicationTargetKind.Executable
        ? Visibility.Visible : Visibility.Collapsed;
    internal InstalledApp? InstalledApp { get; } = installedApp;
    internal IReadOnlyList<string>? FixedExecutables { get; } = fixedExecutables;

    internal async Task LoadIconAsync(ElementTheme theme)
    {
        var lightBackground = InstalledApp?.PackageLogoResource is not null && theme == ElementTheme.Light;
        if (_requestedLightBackground == lightBackground || Kind == ApplicationTargetKind.Directory)
            return;

        _requestedLightBackground = lightBackground;
        var fallbackPath = Kind == ApplicationTargetKind.Executable ? InstallPath : LaunchExecutablePath;
        var icon = await ApplicationIconLoader.LoadAsync(InstalledApp, fallbackPath, lightBackground);
        if (icon is null || _requestedLightBackground != lightBackground)
            return;

        _icon = icon;
        OnPropertyChanged(nameof(Icon));
        OnPropertyChanged(nameof(IconPlaceholderVisibility));
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool IsEditable
    {
        get => _isEditable;
        internal set
        {
            if (SetProperty(ref _isEditable, value))
            {
                OnPropertyChanged(nameof(CanAddExecutable));
                OnPropertyChanged(nameof(CanToggleSelection));
                OnPropertyChanged(nameof(CanRemove));
            }
        }
    }

    internal bool CanChangeWhileRunning
    {
        get => _canChangeWhileRunning;
        set
        {
            if (SetProperty(ref _canChangeWhileRunning, value))
            {
                OnPropertyChanged(nameof(CanAddExecutable));
                OnPropertyChanged(nameof(CanToggleSelection));
                OnPropertyChanged(nameof(CanRemove));
            }
        }
    }

    public bool CanToggleSelection => IsEditable || CanChangeWhileRunning;
    public bool CanRemove => IsManualEntry && (IsEditable || CanChangeWhileRunning);

    public ProcessGroup? RuleGroup
    {
        get => _ruleGroup;
        internal set
        {
            if (!SetProperty(ref _ruleGroup, value))
                return;

            if (value is null)
                ResetInboundTraffic();

            OnPropertyChanged(nameof(IsSelected));
            OnPropertyChanged(nameof(CanToggleSelection));
            OnPropertyChanged(nameof(InboundTrafficVisibility));
            OnPropertyChanged(nameof(CanAddExecutable));
            OnPropertyChanged(nameof(RuleActionsVisibility));
            OnPropertyChanged(nameof(RulePaths));
            OnPropertyChanged(nameof(Executables));
            OnPropertyChanged(nameof(DetailsMessage));
            OnPropertyChanged(nameof(DetailsMessageVisibility));
            NotifyLaunchActions();
        }
    }

    public bool IsSelected => RuleGroup != null;

    // A WinUI PointCollection belongs to one Polyline. A recycled row can bind to a new one.
    public PointCollection? InboundPoints => _inboundPoints is { } points ? [.. points] : null;
    public string InboundRate => _inboundRate;
    public Visibility InboundTrafficVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;

    internal void SampleInboundTraffic(double bytesPerSecond)
    {
        _inboundSamples ??= new Queue<double>(InboundSampleLimit);
        if (_inboundSamples.Count == InboundSampleLimit)
            _inboundSamples.Dequeue();
        _inboundSamples.Enqueue(bytesPerSecond);

        SetProperty(ref _inboundRate, $"{RoutingManager.FormatBytes((ulong)bytesPerSecond)}/s", nameof(InboundRate));
        var peak = Math.Max(1024, _inboundSamples.Max());
        var points = new List<Point>(InboundSampleLimit);
        var index = InboundSampleLimit - _inboundSamples.Count;
        if (index > 0)
        {
            points.Add(new Point(1, 21));
            if (index > 1) points.Add(new Point(1 + (index - 1) * 110d / (InboundSampleLimit - 1), 21));
        }
        foreach (var sample in _inboundSamples)
            points.Add(new Point(1 + index++ * 110d / (InboundSampleLimit - 1), 21 - 18 * sample / peak));

        SetProperty(ref _inboundPoints, points, nameof(InboundPoints));
    }

    internal void ResetInboundTraffic()
    {
        _inboundSamples = null;
        SetProperty(ref _inboundRate, "0 B/s", nameof(InboundRate));
        SetProperty(ref _inboundPoints, null, nameof(InboundPoints));
    }
    public bool CanAddExecutable => IsSelected && (IsEditable || CanChangeWhileRunning);
    public Visibility RuleActionsVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
    public IReadOnlyList<ApplicationRulePath> RulePaths
    {
        get
        {
            if (RuleGroup?.RoutingRule is not { } rule) return [];
            var primary = Kind == ApplicationTargetKind.Executable ? RoutingDirectory : InstallPath;
            var paths = rule.Directories.Select(path => new ApplicationRulePath(this, path, true,
                !path.Equals(primary, StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (var path in rule.Executables)
            {
                var fixedFile = path.Equals(InstallPath, StringComparison.OrdinalIgnoreCase) ||
                    FixedExecutables?.Contains(path, StringComparer.OrdinalIgnoreCase) == true ||
                    (Kind == ApplicationTargetKind.InstalledApplication && !rule.Directories.Contains(InstallPath,
                        StringComparer.OrdinalIgnoreCase) &&
                     path.StartsWith(ProcessPathRules.DirectoryKey(InstallPath), StringComparison.OrdinalIgnoreCase));
                paths.Add(new ApplicationRulePath(this, path, false,
                    !fixedFile && rule.Directories.Count + rule.Executables.Count > 1));
            }
            return paths;
        }
    }
    public IReadOnlyList<ProcessEntry> Executables => RuleGroup is { } group
        ? group.Processes
        : _previewExecutables ?? [];
    public string DetailsMessage => IsSelected ? string.Empty : _previewMessage;
    public Visibility DetailsMessageVisibility => DetailsMessage.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    public string SelectionMessage
    {
        get => _selectionMessage;
        internal set
        {
            if (SetProperty(ref _selectionMessage, value))
                OnPropertyChanged(nameof(SelectionMessageVisibility));
        }
    }
    public Visibility SelectionMessageVisibility => SelectionMessage.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

    public string LaunchExecutablePath => _launchTarget?.ExecutablePath ?? string.Empty;
    public Visibility LaunchActionsVisibility => _launchTarget is not null && IsSelected
        ? Visibility.Visible : Visibility.Collapsed;
    public bool AutoStart => _launchPreferences.AutoStart;
    public bool CanEditAutoStart => IsSelected && _canManageLaunch && _launchTarget is not null;
    public bool CanLaunch => CanEditAutoStart && _canRunLaunchAction && !_isLaunchInProgress;
    public string LaunchButtonText => _isApplicationRunning ? "重启" : "启动";
    public Visibility DirectoryRoutingVisibility => Kind == ApplicationTargetKind.Executable
        ? Visibility.Visible : Visibility.Collapsed;
    public bool IncludeDirectory => _launchPreferences.RoutingDirectory is not null;
    public string RoutingDirectory => _launchPreferences.RoutingDirectory ?? string.Empty;
    public Visibility RoutingDirectoryVisibility => IncludeDirectory ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ChooseLaunchTargetVisibility => IsSelected && Kind != ApplicationTargetKind.Executable &&
        (Kind == ApplicationTargetKind.Directory || _launchTarget is null || _launchPreferences.ExecutablePath is not null)
        ? Visibility.Visible : Visibility.Collapsed;

    internal ApplicationLaunchTarget? LaunchTarget => _launchTarget;
    internal bool IsApplicationRunning => _isApplicationRunning;
    internal bool IsLaunchInProgress
    {
        get => _isLaunchInProgress;
        set => SetProperty(ref _isLaunchInProgress, value, nameof(CanLaunch));
    }

    internal void SetLaunchConfiguration(ApplicationLaunchPreferences preferences, ApplicationLaunchTarget? target)
    {
        if (_launchPreferences.RoutingDirectory != preferences.RoutingDirectory)
        {
            _previewVersion++;
            _previewExecutables = null;
            IsLoadingPreview = false;
            SetPreviewMessage(string.Empty);
            OnPropertyChanged(nameof(Executables));
        }

        if (SetProperty(ref _launchPreferences, preferences, nameof(AutoStart)))
        {
            OnPropertyChanged(nameof(IncludeDirectory));
            OnPropertyChanged(nameof(RoutingDirectory));
            OnPropertyChanged(nameof(RulePaths));
            OnPropertyChanged(nameof(RoutingDirectoryVisibility));
            OnPropertyChanged(nameof(ChooseLaunchTargetVisibility));
        }

        if (SetProperty(ref _launchTarget, target, nameof(LaunchExecutablePath)))
        {
            SetApplicationRunning(false);
            NotifyLaunchActions();
        }
    }

    internal void SetLaunchAvailability(bool canManageLaunch, bool canRunLaunchAction)
    {
        if (_canManageLaunch == canManageLaunch && _canRunLaunchAction == canRunLaunchAction)
            return;
        _canManageLaunch = canManageLaunch;
        _canRunLaunchAction = canRunLaunchAction;
        NotifyLaunchActions();
    }

    internal void SetApplicationRunning(bool value) =>
        SetProperty(ref _isApplicationRunning, value, nameof(LaunchButtonText));

    private void NotifyLaunchActions()
    {
        OnPropertyChanged(nameof(LaunchActionsVisibility));
        OnPropertyChanged(nameof(CanEditAutoStart));
        OnPropertyChanged(nameof(CanLaunch));
        OnPropertyChanged(nameof(ChooseLaunchTargetVisibility));
    }

    internal bool HasPreview => _previewExecutables != null;
    internal bool IsLoadingPreview { get; private set; }

    internal int BeginPreview()
    {
        IsLoadingPreview = true;
        SetPreviewMessage("正在读取可执行程序…");
        return ++_previewVersion;
    }

    internal void CompletePreview(int version, IReadOnlyList<ProcessEntry>? executables, string message)
    {
        if (version != _previewVersion)
            return;

        _previewExecutables = executables;
        IsLoadingPreview = false;
        OnPropertyChanged(nameof(Executables));
        SetPreviewMessage(message);
    }

    private void SetPreviewMessage(string message)
    {
        _previewMessage = message;
        OnPropertyChanged(nameof(DetailsMessage));
        OnPropertyChanged(nameof(DetailsMessageVisibility));
    }
}
