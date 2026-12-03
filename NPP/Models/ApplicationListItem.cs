using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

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
    private string _selectionMessage = string.Empty;
    private bool _isExpanded;
    private bool _isEditable;
    private ProcessGroup? _ruleGroup;

    public string SourceKey { get; } = sourceKey;
    public string Name { get; } = name;
    public string InstallPath { get; } = installPath;
    public ApplicationTargetKind Kind { get; } = kind;
    public string Initial => InstalledApp?.Initial ?? (Name.Length == 0 ? "?" : Name[..1].ToUpperInvariant());
    public bool IsManualEntry => Kind != ApplicationTargetKind.InstalledApplication;
    public Visibility RemoveVisibility => IsManualEntry ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ApplicationIconVisibility => Kind == ApplicationTargetKind.InstalledApplication
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FolderIconVisibility => Kind == ApplicationTargetKind.Directory
        ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ExecutableIconVisibility => Kind == ApplicationTargetKind.Executable
        ? Visibility.Visible : Visibility.Collapsed;
    internal InstalledApp? InstalledApp { get; } = installedApp;
    internal IReadOnlyList<string>? FixedExecutables { get; } = fixedExecutables;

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

    internal bool HasPreview => _previewExecutables != null;
    internal bool IsLoadingPreview { get; private set; }

    internal void BeginPreview()
    {
        IsLoadingPreview = true;
        SetPreviewMessage("正在读取可执行程序…");
    }

    internal void CompletePreview(IReadOnlyList<ProcessEntry>? executables, string message)
    {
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
