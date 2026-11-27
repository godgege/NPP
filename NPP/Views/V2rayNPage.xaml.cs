using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Netch.App.Services;
using Serilog;
using WinRT.Interop;

namespace Netch.App.Views;

public sealed partial class V2rayNPage : Page
{
    private readonly EmbeddedV2rayNService _client;
    private readonly V2rayNUpdateService _updates;
    private bool _active;
    private bool _updateChecked;
    private Version? _waitingForVersion;
    private V2rayNRelease? _availableUpdate;

    public V2rayNPage()
    {
        InitializeComponent();
        _client = App.Services.GetRequiredService<EmbeddedV2rayNService>();
        _updates = App.Services.GetRequiredService<V2rayNUpdateService>();
    }

    private void Page_Loaded(object sender, RoutedEventArgs args)
    {
        _active = true;
        _client.StateChanged += Client_StateChanged;
        UpdateState();
        if (NetchAppContext.Current?.Settings.StartEmbeddedClientWhenOpened == true)
            _ = StartClientAsync();
        if (!_updateChecked)
            _ = CheckForUpdateAsync();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs args)
    {
        _active = false;
        _client.StateChanged -= Client_StateChanged;
        _client.SetVisible(false);
    }

    private async Task StartClientAsync()
    {
        try { await _client.EnsureStartedAsync(WindowNative.GetWindowHandle(App.MainWindow)); }
        catch { /* The service exposes a logged, actionable error in this page. */ }
        if (_active)
            UpdateState();
    }

    private void Client_StateChanged(object? sender, EventArgs args) => UpdateState();

    private void UpdateState()
    {
        ClientStatus.Text = _client.StatusText;
        StartupProgress.IsActive = _client.IsStarting;
        StartupProgress.Visibility = _client.IsStarting ? Visibility.Visible : Visibility.Collapsed;
        StartClientButton.Visibility = !_client.IsReady && !_client.IsStarting ? Visibility.Visible : Visibility.Collapsed;
        StatusPanel.Visibility = _client.IsReady ? Visibility.Collapsed : Visibility.Visible;
        UpdateBounds();
        _client.SetVisible(_active && _client.IsReady);
        if (_client.IsReady && _waitingForVersion is { } pending && _updates.PendingVersion is null)
        {
            _waitingForVersion = null;
            var installed = _updates.InstalledVersion;
            SetUpdateBanner($"v2rayN {installed}", installed == pending ? "升级已完成" : "已启动原有版本",
                InfoBarSeverity.Informational, "检查更新");
        }
    }

    private async Task CheckForUpdateAsync()
    {
        _updateChecked = true;
        _availableUpdate = null;
        var installed = _updates.InstalledVersion;
        if (_updates.PendingVersion is { } pending && pending > installed)
        {
            ShowDownloaded(pending);
            return;
        }

        var token = _client.ShutdownToken;
        var title = installed is null ? "v2rayN" : $"v2rayN {installed}";
        SetUpdateBanner(title, "正在检查更新…", InfoBarSeverity.Informational, "检查中…", enabled: false);
        try
        {
            _availableUpdate = await _updates.CheckAsync(token);
            if (_availableUpdate is { } update)
            {
                SetUpdateBanner($"发现 v2rayN {update.Version}", $"当前 {installed} · 下次启动代理节点时应用升级",
                    InfoBarSeverity.Informational, "升级");
            }
            else
            {
                SetUpdateBanner(title, "未发现可用的桌面 AOT 更新", InfoBarSeverity.Informational, "检查更新");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Log.Warning(exception, "Could not check for a compatible v2rayN release");
            SetUpdateBanner(title, "检查更新失败，请稍后重试", InfoBarSeverity.Warning, "重试");
        }
    }

    private async void UpdateActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_availableUpdate is not { } update)
        {
            await CheckForUpdateAsync();
            return;
        }

        var token = _client.ShutdownToken;
        var title = $"v2rayN {update.Version}";
        SetUpdateBanner(title, "正在下载并校验更新…", InfoBarSeverity.Informational, "下载中…", enabled: false);
        try
        {
            await _updates.DownloadAsync(update, token);
            _availableUpdate = null;
            ShowDownloaded(update.Version);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Log.Warning(exception, "Could not stage the v2rayN update to {Version}", update.Version);
            SetUpdateBanner(title, "下载或校验失败，请重试", InfoBarSeverity.Warning, "重新下载");
        }
    }

    private void ShowDownloaded(Version version)
    {
        _waitingForVersion = version;
        SetUpdateBanner($"v2rayN {version} 已下载", "下次启动代理节点时生效", InfoBarSeverity.Success, null);
    }

    private void SetUpdateBanner(string title, string message, InfoBarSeverity severity, string? action, bool enabled = true)
    {
        VersionBanner.Title = title;
        VersionBanner.Message = message;
        VersionBanner.Severity = severity;
        UpdateActionButton.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateActionButton.Content = action;
        UpdateActionButton.IsEnabled = enabled;
    }

    private void StartClientButton_Click(object sender, RoutedEventArgs args) => _ = StartClientAsync();
    private void ClientSlot_LayoutUpdated(object? sender, object args) => UpdateBounds();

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
