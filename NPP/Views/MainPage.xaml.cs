using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;
using NPP.Models;
using NPP.ViewModels;
using NPP.Services;

namespace NPP.Views;

public sealed partial class MainPage : Page, INotifyPropertyChanged
{
    private bool _isPageActive;
    private bool _shouldLoadHomeContent;

    public MainViewModel ViewModel { get; }
    public ProxyConnectivityService Connectivity { get; }

    public bool ShouldLoadHomeContent => _shouldLoadHomeContent;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MainPage()
    {
        ViewModel = App.Services.GetRequiredService<MainViewModel>();
        Connectivity = App.Services.GetRequiredService<ProxyConnectivityService>();
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isPageActive = true;
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.RoutingStartFailed -= ViewModel_RoutingStartFailed;
        ViewModel.RoutingStartFailed += ViewModel_RoutingStartFailed;
        ViewModel.RoutingStopFailed -= ViewModel_RoutingStopFailed;
        ViewModel.RoutingStopFailed += ViewModel_RoutingStopFailed;
        ViewModel.ApplicationSearchCleared -= ViewModel_ApplicationSearchCleared;
        ViewModel.ApplicationSearchCleared += ViewModel_ApplicationSearchCleared;
        Connectivity.SetHomeEndpoint(ViewModel.ProxyHost, ViewModel.ProxyPort);
        TryMaterializeHomeContent();
        IsTabStop = true;
        Focus(FocusState.Programmatic);
        IsTabStop = false;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isPageActive = false;
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        ViewModel.RoutingStartFailed -= ViewModel_RoutingStartFailed;
        ViewModel.RoutingStopFailed -= ViewModel_RoutingStopFailed;
        ViewModel.ApplicationSearchCleared -= ViewModel_ApplicationSearchCleared;
    }

    private void ViewModel_RoutingStartFailed(object? sender, string message)
        => ShowRoutingFailure("无法启动分流", message);

    private void ViewModel_RoutingStopFailed(object? sender, string message)
        => ShowRoutingFailure("无法停止分流", message);

    private void ViewModel_ApplicationSearchCleared(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_isPageActive || !string.IsNullOrWhiteSpace(ViewModel.SearchText) ||
                ApplicationList is not { IsLoaded: true } list || list.Items.Count == 0)
                return;

            list.UpdateLayout();
            list.ScrollIntoView(list.Items[0], ScrollIntoViewAlignment.Leading);
        });
    }

    private void ShowRoutingFailure(string title, string message)
    {
        if (!_isPageActive)
            return;

        RoutingFeedbackTitle.Text = title;
        RoutingStartFeedbackText.Text = message;
        FlyoutBase.ShowAttachedFlyout(RoutingStartStopButton);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ProxyHost) or nameof(MainViewModel.ProxyPort))
            Connectivity.SetHomeEndpoint(ViewModel.ProxyHost, ViewModel.ProxyPort);
        if (e.PropertyName == nameof(MainViewModel.IsHomeLoaded))
            TryMaterializeHomeContent();
        if (e.PropertyName == nameof(MainViewModel.IsRoutingRunning) &&
            _shouldLoadHomeContent && RoutingStartStopButton is { } button)
            UpdateRoutingButtonStyle(button);
    }

    private void RoutingStartStopButton_Loaded(object sender, RoutedEventArgs e) =>
        UpdateRoutingButtonStyle((Button)sender);

    private void UpdateRoutingButtonStyle(Button button)
    {
        var styleKey = ViewModel.IsRoutingRunning ? "HomeRunningActionButtonStyle" : "HomePrimaryActionButtonStyle";
        button.Style = (Style)Application.Current.Resources[styleKey];
    }

    private void TryMaterializeHomeContent()
    {
        if (_shouldLoadHomeContent || !_isPageActive || !ViewModel.IsHomeLoaded)
            return;

        _shouldLoadHomeContent = true;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShouldLoadHomeContent)));
    }

    private async void ApplicationList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not ApplicationListItem row || row.Kind == ApplicationTargetKind.Directory)
            return;

        if (args.Phase == 0)
        {
            // Let the virtualized row lay out before requesting its icon.
            args.RegisterUpdateCallback(ApplicationList_ContainerContentChanging);
            return;
        }

        await row.LoadIconAsync(sender.ActualTheme);
    }

    private async void ApplicationIcon_ActualThemeChanged(FrameworkElement sender, object args)
    {
        if (sender.IsLoaded && sender.DataContext is ApplicationListItem row)
            await row.LoadIconAsync(sender.ActualTheme);
    }

    private async void AppCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: ApplicationListItem row } checkBox)
            return;

        var isChecked = checkBox.IsChecked == true;
        checkBox.IsChecked = row.IsSelected;
        try
        {
            await ViewModel.SetApplicationSelectedAsync(row, isChecked);
        }
        finally
        {
            if (ReferenceEquals(checkBox.Tag, row))
                checkBox.IsChecked = row.IsSelected;
        }
    }

    private async void ApplicationAutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: ApplicationListItem row } checkBox)
            return;

        try
        {
            await ViewModel.SetApplicationAutoStartAsync(row, checkBox.IsChecked == true);
        }
        finally
        {
            if (ReferenceEquals(checkBox.Tag, row))
                checkBox.IsChecked = row.AutoStart;
        }
    }

    private async void LaunchApplication_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationListItem row })
            await ViewModel.LaunchOrRestartApplicationAsync(row);
    }

    private async void ApplicationDirectoryRouting_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: ApplicationListItem row } checkBox)
            return;

        try
        {
            await ViewModel.SetApplicationDirectoryRoutingAsync(row, checkBox.IsChecked == true);
        }
        finally
        {
            if (ReferenceEquals(checkBox.Tag, row))
                checkBox.IsChecked = row.IncludeDirectory;
        }
    }

    private async void ChangeRoutingDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationListItem row })
            await ViewModel.ChangeApplicationRoutingDirectoryAsync(row);
    }

    private async void ChooseApplicationLaunchTarget_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationListItem row })
            await ViewModel.ChooseApplicationLaunchTargetAsync(row);
    }

    private async void ApplicationDetails_Expanding(Expander sender, ExpanderExpandingEventArgs args)
    {
        // Let the Expander finish changing its state and updating the two-way binding first.
        await Task.Yield();
        if (_isPageActive && sender.IsExpanded && sender.DataContext is ApplicationListItem row)
            await ViewModel.ShowApplicationDetailsAsync(row);
    }

    private void ApplicationRowControls_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Reserve the measured width inside the Expander while the controls stay beside its header button.
        if (sender is FrameworkElement { Tag: FrameworkElement space })
            space.Width = e.NewSize.Width;
    }

    private void ApplicationListHeader_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width == e.PreviousSize.Width)
            return;

        bool wrapControls = e.NewSize.Width < 740;
        Grid.SetColumnSpan(ApplicationListHeaderTitle, wrapControls ? 2 : 1);
        Grid.SetRow(ApplicationListHeaderControls, wrapControls ? 1 : 0);
        Grid.SetColumn(ApplicationListHeaderControls, wrapControls ? 0 : 1);
        Grid.SetColumnSpan(ApplicationListHeaderControls, wrapControls ? 2 : 1);
        ApplicationListHeaderControls.Margin = wrapControls ? new Thickness(0, 8, 0, 0) : new Thickness();
    }

    private void ClearSelection_Click(object sender, RoutedEventArgs e)
    {
        ViewModel.ClearSelection();
    }

    private async void AdvancedSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanBrowseApplications)
            return;

        ApplyAdvancedProxySettings(ViewModel.GetAdvancedProxySettings());
        AdvancedProxyErrorBar.IsOpen = false;
        AdvancedProxyDialog.XamlRoot = XamlRoot;

        try
        {
            await AdvancedProxyDialog.ShowAsync();
        }
        catch (Exception exception)
        {
            App.MainWindow.ShowNotification($"分流设置无法打开：{exception.GetBaseException().Message}", isInfo: false);
        }
    }

    private void CheckConnectivity_Click(object sender, RoutedEventArgs e)
    {
        if (Connectivity.Home.CanCheck)
            _ = Connectivity.CheckHomeAsync(ViewModel.ProxyHost, ViewModel.ProxyPort, userInitiated: true);
    }

    private async void AdvancedProxyDialog_PrimaryButtonClick(
        ContentDialog sender,
        ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var settings = new MainViewModel.AdvancedProxySettings(
                AdvancedUdpToggle.IsOn,
                AdvancedChildProcessToggle.IsOn,
                AdvancedBypassLanToggle.IsOn,
                AdvancedDnsHostTextBox.Text,
                RoutingAutoStartToggle.IsOn);

            await ViewModel.SaveAdvancedProxySettingsAsync(settings);
        }
        catch (Exception exception)
        {
            args.Cancel = true;
            AdvancedProxyErrorBar.Message = exception.GetBaseException().Message;
            AdvancedProxyErrorBar.IsOpen = true;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void AdvancedProxyDialog_SecondaryButtonClick(
        ContentDialog sender,
        ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        AdvancedProxyErrorBar.IsOpen = false;
        ApplyAdvancedProxySettings(MainViewModel.GetDefaultAdvancedProxySettings());
    }

    private void ApplyAdvancedProxySettings(MainViewModel.AdvancedProxySettings settings)
    {
        RoutingAutoStartToggle.IsOn = settings.AutoStart;
        AdvancedUdpToggle.IsOn = settings.EnableUdp;
        AdvancedChildProcessToggle.IsOn = settings.IncludeChildProcesses;
        AdvancedBypassLanToggle.IsOn = settings.BypassLan;
        AdvancedDnsHostTextBox.Text = settings.DnsHost;
        UpdateAdvancedProxyDependencies();
    }

    private void AdvancedUdpToggle_Toggled(object sender, RoutedEventArgs e)
    {
        AdvancedProxyErrorBar.IsOpen = false;
        UpdateAdvancedProxyDependencies();
    }

    private void AdvancedDnsHostTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        AdvancedProxyErrorBar.IsOpen = false;
    }

    private void AdvancedProxyDialogContent_Tapped(object sender, TappedRoutedEventArgs e)
    {
        if (AdvancedDnsHostTextBox.FocusState == FocusState.Unfocused ||
            e.OriginalSource is not DependencyObject source ||
            IsInsideControl(source, AdvancedProxyDialogContent))
            return;

        var wasTabStop = AdvancedProxyDialog.IsTabStop;
        try
        {
            AdvancedProxyDialog.IsTabStop = true;
            AdvancedProxyDialog.Focus(FocusState.Pointer);
        }
        finally
        {
            AdvancedProxyDialog.IsTabStop = wasTabStop;
        }
    }

    private static bool IsInsideControl(DependencyObject source, DependencyObject boundary)
    {
        for (DependencyObject? current = source;
             current is not null && current != boundary;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is Control)
                return true;
        }

        return false;
    }

    private void UpdateAdvancedProxyDependencies()
    {
        AdvancedDnsSection.Visibility = AdvancedUdpToggle.IsOn
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void RemoveApplicationEntry_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationListItem row })
            await ViewModel.RemoveApplicationEntryAsync(row);
    }

    private async void AddGroupDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationListItem row })
            await ViewModel.PickGroupDirectoryAsync(row);
    }

    private async void RemoveRulePath_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ApplicationRulePath path })
            await ViewModel.ChangeGroupPathAsync(path.Row, path.Path, path.IsDirectory, remove: true);
    }

    private void AddExeToGroup_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ProcessGroup group })
            ViewModel.AddExeToGroupCommand.Execute(group);
    }
}

