using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NPP.Services;
using NPP.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace NPP.Views;

public sealed partial class LogPage : Page
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(500);
    private readonly DispatcherQueueTimer _refreshTimer;
    private bool _active;
    private bool _paused;
    private long _version = -1;
    private int _displayedCount;

    public LogViewModel ViewModel { get; }

    public LogPage()
    {
        ViewModel = App.Services.GetRequiredService<LogViewModel>();
        InitializeComponent();
        _refreshTimer = DispatcherQueue.CreateTimer();
        _refreshTimer.Interval = RefreshInterval;
        _refreshTimer.Tick += (_, _) => RefreshEntries();
    }

    private void LogPage_Loaded(object sender, RoutedEventArgs args)
    {
        _active = true;
        if (_paused)
            return;

        RefreshEntries();
        _refreshTimer.Start();
    }

    private void LogPage_Unloaded(object sender, RoutedEventArgs args)
    {
        _active = false;
        _refreshTimer.Stop();
    }

    private void Filter_Changed(object sender, RoutedEventArgs args)
    {
        if (!_active)
            return;

        RefreshEntries(resetView: true);
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs args)
    {
        _paused = !_paused;
        RefreshIcon.Glyph = _paused ? "\uE768" : "\uE769";
        RefreshLabel.Text = _paused ? "继续刷新" : "暂停刷新";
        if (_paused)
        {
            _refreshTimer.Stop();
            UpdateLogCount();
        }
        else
        {
            RefreshEntries(resetView: true);
            _refreshTimer.Start();
        }
    }

    private void RefreshEntries(bool resetView = false)
    {
        // Follow the newest events at the top. Let a user reading older rows keep that view.
        if (!_active || (!resetView && LogScrollViewer.VerticalOffset > 4))
            return;

        var query = LogQueryBox.Text.Trim();
        var issuesOnly = LevelFilter.SelectedIndex == 1;
        var snapshot = ViewModel.ReadSnapshot(ProcessEventsToggle.IsOn, issuesOnly, resetView ? -1 : _version, query);
        if (snapshot is null)
            return;

        _version = snapshot.Version;
        LogRows.ItemsSource = snapshot.Entries;
        if (resetView)
            LogScrollViewer.ChangeView(null, 0, null, disableAnimation: true);

        _displayedCount = snapshot.Entries.Count;
        EmptyLogText.Visibility = _displayedCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyLogText.Text = query.Length == 0 && !issuesOnly ? "暂无日志" : "没有匹配的日志";
        UpdateLogCount();
    }

    private void UpdateLogCount()
    {
        var count = _displayedCount == UiLogSink.DisplayLimit ? $"最近 {_displayedCount} 条" : $"{_displayedCount} 条";
        var status = _paused ? "已暂停刷新" : "最新在前";
        LogCount.Text = $"{count} · {status}";
    }

    private static Visibility ShowRegularLevel(bool isIssue) => isIssue ? Visibility.Collapsed : Visibility.Visible;

    private async void LogFileAction_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not MenuFlyoutItem { Tag: string action })
            return;

        LogFileMenuButton.IsEnabled = false;
        try
        {
            var path = await Task.Run(() => action switch
            {
                "Directory" => Directory.Exists(ViewModel.LogDirectory) ? ViewModel.LogDirectory : null,
                "CrashDirectory" => Directory.Exists(ViewModel.CrashLogDirectory) ? ViewModel.CrashLogDirectory : null,
                _ => ViewModel.FindLatestLogFile()
            });
            if (path is null)
            {
                ShowFileStatus(action == "CrashDirectory" ? "当前没有崩溃日志。" : "当前没有可打开的本地日志。",
                    InfoBarSeverity.Informational);
                return;
            }

            if (action == "Copy")
            {
                var content = new DataPackage();
                content.SetText(path);
                Clipboard.SetContent(content);
                ShowFileStatus("已复制日志文件路径。", InfoBarSeverity.Success);
            }
            else
            {
                await Task.Run(() =>
                {
                    using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                });
                FileActionStatus.IsOpen = false;
            }
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "打开或复制日志路径失败（{Action}）", action);
            ShowFileStatus("无法打开或复制日志路径，请检查日志目录。", InfoBarSeverity.Warning);
        }
        finally
        {
            LogFileMenuButton.IsEnabled = true;
        }
    }

    private void ShowFileStatus(string message, InfoBarSeverity severity)
    {
        FileActionStatus.Severity = severity;
        FileActionStatus.Message = message;
        FileActionStatus.IsOpen = true;
    }
}
