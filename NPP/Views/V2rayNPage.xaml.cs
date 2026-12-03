using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NPP.Nodes.V2rayN;
using NPP.Configuration;
using WinRT.Interop;

namespace NPP.Views;

public sealed partial class V2rayNPage : Page
{
    private readonly EmbeddedV2rayNService _client;
    private readonly V2rayNUpdateService _updates;
    private bool _active;
    private bool _settingsOpen;
    private bool _startAttempted;
    private Task? _startupTask;

    public V2rayNPage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<EmbeddedV2rayNService>();
        _updates = App.Services.GetRequiredService<V2rayNUpdateService>();
    }

    private void Page_Loaded(object sender, RoutedEventArgs args)
    {
        _active = true;
        ClientTabs.SelectedItem = V2rayNTab;
        _client.StateChanged += Client_StateChanged;
        UpdateState();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        _active = false;
        _client.StateChanged -= Client_StateChanged;
        _client.SetVisible(false);
    }

    private Task StartClientAsync() => _startupTask is { IsCompleted: false }
        ? _startupTask : _startupTask = StartClientCoreAsync();

    private async Task StartClientCoreAsync()
    {
        _startAttempted = true;
        try
        {
            await _client.EnsureStartedAsync(WindowNative.GetWindowHandle(App.MainWindow));
            if (_client.IsReady)
                _startAttempted = false;
        }
        catch { /* The service exposes a logged, actionable error in this page. */ }
        if (_active)
            UpdateState();
    }

    private void Client_StateChanged(object? sender, EventArgs args) => UpdateState();

    private void UpdateState()
    {
        var installed = _updates.InstalledVersion;
        var busy = _client.IsStarting || _client.IsStopping;
        ClientStatus.Text = _client.StatusText;
        ClientDescription.Text = _client.IsStopping ? "正在停止客户端及其代理核心，请稍候。"
            : _client.IsDownloading ? "下载完成后将自动启动客户端，可以取消后稍后重试。"
            : _client.IsStarting ? "正在启动独立客户端，请稍候。"
            : installed is null ? "首次启动会下载客户端，完成后在此管理节点和订阅。"
            : "客户端已下载。点击启动后，在此管理节点和订阅。";
        ClientPlaceholderIcon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
        StartupProgress.IsActive = busy && !_client.IsDownloading;
        StartupProgress.Visibility = StartupProgress.IsActive ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.Visibility = _client.IsDownloading ? Visibility.Visible : Visibility.Collapsed;
        DownloadProgress.IsIndeterminate = _client.DownloadPercentage is null;
        DownloadProgress.Value = _client.DownloadPercentage ?? 0;
        CancelDownloadButton.Visibility = _client.IsStarting ? Visibility.Visible : Visibility.Collapsed;
        CancelDownloadButton.Content = _client.IsDownloading ? "取消下载" : "取消启动";
        StartClientButton.Content = _startAttempted ? "重试启动" : "启动 v2rayN";
        StartClientButton.Visibility = !_client.IsReady && !busy ? Visibility.Visible : Visibility.Collapsed;
        StartClientButton.IsEnabled = !_client.ShutdownToken.IsCancellationRequested;
        StatusPanel.Visibility = _client.IsReady ? Visibility.Collapsed : Visibility.Visible;
        UpdateClientVisibility();
    }

    private void StartClientButton_Click(object sender, RoutedEventArgs args) => _ = StartClientAsync();

    private async void CancelDownloadButton_Click(object sender, RoutedEventArgs args) => await _client.CancelStartupAsync();

    public void UpdateClientVisibility()
    {
        UpdateBounds();
        _client.SetVisible(_active && !_settingsOpen && _client.IsReady &&
            ClientTabs.SelectedItem == V2rayNTab && ClientSlot.XamlRoot is not null &&
            ClientSlot.ActualWidth > 0 && ClientSlot.ActualHeight > 0);
    }

    private async void NodeSettings_Click(object sender, RoutedEventArgs args)
    {
        if (_settingsOpen)
            return;

        NodeAutoStartToggle.IsOn = App.State.Settings.Nodes.AutoStart;
        NodeSettingsErrorBar.IsOpen = false;
        NodeSettingsDialog.XamlRoot = XamlRoot;
        _settingsOpen = true;
        UpdateClientVisibility();
        try { await NodeSettingsDialog.ShowAsync(); }
        catch (Exception exception)
        {
            App.MainWindow.ShowNotification($"节点设置无法打开：{exception.GetBaseException().Message}", isInfo: false);
        }
        finally
        {
            _settingsOpen = false;
            UpdateClientVisibility();
        }
    }

    private async void NodeSettingsDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        var previous = App.State.Settings.Nodes.AutoStart;
        try
        {
            App.State.Settings.Nodes.AutoStart = NodeAutoStartToggle.IsOn;
            await App.Services.GetRequiredService<SettingsStore>().SaveOrThrowAsync();
        }
        catch (Exception exception)
        {
            App.State.Settings.Nodes.AutoStart = previous;
            args.Cancel = true;
            NodeSettingsErrorBar.Message = exception.GetBaseException().Message;
            NodeSettingsErrorBar.IsOpen = true;
        }
        finally { deferral.Complete(); }
    }

    private void ClientSlot_LayoutUpdated(object? sender, object args) => UpdateClientVisibility();

    private void UpdateBounds()
    {
        if (!_active || ClientSlot.XamlRoot is null || ClientSlot.ActualWidth <= 0 || ClientSlot.ActualHeight <= 0)
            return;
        var bounds = ClientSlot.TransformToVisual(null).TransformBounds(
            new Windows.Foundation.Rect(0, 0, ClientSlot.ActualWidth, ClientSlot.ActualHeight));
        var scale = ClientSlot.XamlRoot.RasterizationScale;
        _client.SetBounds((int)Math.Round(bounds.X * scale), (int)Math.Round(bounds.Y * scale),
            (int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale));
    }
}
