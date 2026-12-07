using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using NPP.Routing;
using NPP.Services;

namespace NPP.Models;

public enum ApplicationTargetKind
{
    InstalledApplication,
    Directory,
    Executable
}

public sealed class ApplicationListItem(
    string sourceKey, string name, string installPath, ApplicationTargetKind kind,
    InstalledApp? installedApp = null, IReadOnlyList<string>? fixedExecutables = null) : ObservableObject
{
    private IReadOnlyList<ProcessEntry>? _previewExecutables;
    private string _previewMessage = string.Empty;
    private int _previewVersion;
    private string _selectionMessage = string.Empty;
    private bool _isExpanded;
    private bool _isEditable;
    private ProcessGroup? _ruleGroup;
    private bool _isApplicationRunning;
    private bool _isLaunchInProgress;
    private bool _canManageLaunch;
    private bool _canRunLaunchAction;
    private ApplicationLaunchPreferences _launchPreferences = new();
    private ApplicationLaunchTarget? _launchTarget;
    private bool _iconRequested;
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

    internal async Task LoadIconAsync()
    {
        if (_iconRequested || Kind == ApplicationTargetKind.Directory)
            return;

        _iconRequested = true;
        var fallbackPath = Kind == ApplicationTargetKind.Executable ? InstallPath : LaunchExecutablePath;
        var icon = await ApplicationIconLoader.LoadAsync(InstalledApp, fallbackPath);
        if (icon is null)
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
                OnPropertyChanged(nameof(CanAddExecutable));
        }
    }

    public ProcessGroup? RuleGroup
    {
        get => _ruleGroup;
        internal set
        {
            if (!SetProperty(ref _ruleGroup, value))
                return;

            OnPropertyChanged(nameof(IsSelected));
            OnPropertyChanged(nameof(SelectionHighlightVisibility));
            OnPropertyChanged(nameof(CanAddExecutable));
            OnPropertyChanged(nameof(RuleActionsVisibility));
            OnPropertyChanged(nameof(Executables));
            OnPropertyChanged(nameof(DetailsMessage));
            OnPropertyChanged(nameof(DetailsMessageVisibility));
            NotifyLaunchActions();
        }
    }

    public bool IsSelected => RuleGroup != null;
    public Visibility SelectionHighlightVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
    public bool CanAddExecutable => IsEditable && IsSelected && !IsManualEntry;
    public Visibility RuleActionsVisibility => IsSelected && !IsManualEntry ? Visibility.Visible : Visibility.Collapsed;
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
