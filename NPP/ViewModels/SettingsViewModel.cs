using System.Diagnostics;
using NPP.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NPP;
using NPP.Services;
using NPP.Configuration;
using Windows.ApplicationModel;

namespace NPP.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly ApplicationState _appState;
    private readonly SettingsStore _settingsStore;
    private readonly StartupRegistrationService _startupRegistration;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private bool _updatingStartup;
    private int _saveVersion;

    public string UserDataDirectory => _appState.DataDirectory;
    public string CurrentVersionText => $"当前版本 {ApplicationVersion.FromAssembly(typeof(App).Assembly).Format()}";
    public string UpdateDescription => PackageInstallation.UpdateDescription();

    public SettingsViewModel(
        ApplicationState appState,
        SettingsStore settingsStore,
        StartupRegistrationService startupRegistration)
    {
        _appState = appState;
        _settingsStore = settingsStore;
        _startupRegistration = startupRegistration;
        _exitWhenClosed = appState.Settings.ExitWhenClosed;
        _minimizeWhenStarted = appState.Settings.MinimizeWhenStarted;
    }

    // Startup behavior
    [ObservableProperty] private bool _exitWhenClosed;
    [ObservableProperty] private bool _minimizeWhenStarted;
    [ObservableProperty] private bool _runAtStartup;
    [ObservableProperty] private bool _canChangeStartup;
    [ObservableProperty] private string _startupHelp = "登录 Windows 后启动 NPP。";

    partial void OnExitWhenClosedChanged(bool value) => ApplySetting(() =>
        _appState.Settings.ExitWhenClosed = value);

    partial void OnMinimizeWhenStartedChanged(bool value) => ApplySetting(() =>
        _appState.Settings.MinimizeWhenStarted = value);

    public async Task RefreshStartupAsync(bool? enable = null)
    {
        if (_updatingStartup || (enable.HasValue && !CanChangeStartup))
            return;

        var canChangeStartup = CanChangeStartup;
        _updatingStartup = true;
        CanChangeStartup = false;
        try
        {
            var status = await _startupRegistration.ReadOrChangeAsync(enable);
            RunAtStartup = status is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
            CanChangeStartup = status is StartupTaskState.Enabled or StartupTaskState.Disabled;
            StartupHelp = status switch
            {
                null => "安装版可设置登录自启动。",
                StartupTaskState.DisabledByUser => "已在 Windows 启动应用设置中关闭，可在那里重新启用。",
                StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy => "此启动项由 Windows 策略管理。",
                _ => "登录 Windows 后启动 NPP。"
            };
            if (enable.HasValue)
            {
                _appState.Settings.RunAtStartup = RunAtStartup;
                QueuePersist();
            }
        }
        catch (Exception e)
        {
            Serilog.Log.Warning(e, "Could not access Windows login startup");
            CanChangeStartup = canChangeStartup;
            StartupHelp = "无法访问 Windows 启动项。";
        }
        finally { _updatingStartup = false; }
    }

    [RelayCommand]
    private async Task OpenUserDataDirectoryAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(UserDataDirectory);
                using var process = Process.Start(new ProcessStartInfo(UserDataDirectory) { UseShellExecute = true });
            });
        }
        catch (Exception exception)
        {
            Serilog.Log.Warning(exception, "Unable to open NPP user data directory {Path}", UserDataDirectory);
            App.MainWindow.ShowNotification($"无法打开数据目录：{exception.Message}", isInfo: false);
        }
    }

    private void ApplySetting(Action apply)
    {
        apply();
        QueuePersist();
    }

    private void QueuePersist()
    {
        var version = Interlocked.Increment(ref _saveVersion);
        _ = PersistLatestAsync(version);
    }

    private async Task PersistLatestAsync(int version)
    {
        // Coalesce a quick sequence of clicks while keeping the in-memory
        // setting effective synchronously on every toggle.
        await Task.Delay(120);
        if (version != Volatile.Read(ref _saveVersion))
            return;

        await _saveGate.WaitAsync();
        try
        {
            if (version == Volatile.Read(ref _saveVersion))
            {
                await _settingsStore.SaveOrThrowAsync();
            }
        }
        catch (Exception e)
        {
            Serilog.Log.Error(e, "Failed to automatically save settings");
            if (version == Volatile.Read(ref _saveVersion))
            {
                App.MainWindow.ShowNotification($"设置自动保存失败：{e.Message}", isInfo: false);
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }
}
