using System.Diagnostics;
using NPP.Models;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NPP;
using NPP.Services;
using NPP.Configuration;

namespace NPP.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private readonly ApplicationState _appState;
    private readonly SettingsStore _settingsStore;
    private readonly StartupRegistrationService _startupRegistration;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private bool _isLoading;
    private bool _isRollingBack;
    private int _saveVersion;

    public VelopackUpdateService UpdateService { get; }
    public string UserDataDirectory => _appState.DataDirectory;

    public SettingsViewModel(
        ApplicationState appState,
        SettingsStore settingsStore,
        StartupRegistrationService startupRegistration,
        VelopackUpdateService updateService)
    {
        _appState = appState;
        _settingsStore = settingsStore;
        _startupRegistration = startupRegistration;
        UpdateService = updateService;
        _isLoading = true;
        try
        {
            LoadSettings();
        }
        finally
        {
            _isLoading = false;
        }

    }

    // Startup behavior
    [ObservableProperty] private bool _exitWhenClosed;
    [ObservableProperty] private bool _minimizeWhenStarted;
    [ObservableProperty] private bool _runAtStartup;
    [ObservableProperty] private bool _checkUpdateWhenOpened;
    [ObservableProperty] private bool _checkBetaUpdate;

    private void LoadSettings()
    {
        var s = _appState.Settings;
        ExitWhenClosed = s.ExitWhenClosed;
        MinimizeWhenStarted = s.MinimizeWhenStarted;
        RunAtStartup = s.RunAtStartup;
        CheckUpdateWhenOpened = s.CheckUpdateWhenOpened;
        CheckBetaUpdate = s.CheckBetaUpdate;
    }

    partial void OnExitWhenClosedChanged(bool value) => ApplySetting(() =>
        _appState.Settings.ExitWhenClosed = value);

    partial void OnMinimizeWhenStartedChanged(bool value) => ApplySetting(() =>
        _appState.Settings.MinimizeWhenStarted = value);

    partial void OnCheckUpdateWhenOpenedChanged(bool value) => ApplySetting(() =>
        _appState.Settings.CheckUpdateWhenOpened = value);

    partial void OnCheckBetaUpdateChanged(bool value) => ApplySetting(() =>
        _appState.Settings.CheckBetaUpdate = value);

    partial void OnRunAtStartupChanged(bool value)
    {
        if (_isLoading || _isRollingBack)
            return;

        var previousValue = _appState.Settings.RunAtStartup;
        try
        {
            _startupRegistration.Apply(value);
            _appState.Settings.RunAtStartup = value;
            QueuePersist();
        }
        catch (Exception e)
        {
            Serilog.Log.Error(e, "Failed to update the Windows startup setting");
            try
            {
                _startupRegistration.Apply(previousValue);
            }
            catch (Exception rollbackException)
            {
                Serilog.Log.Error(rollbackException, "Failed to restore the Windows startup setting");
            }

            _isRollingBack = true;
            RunAtStartup = previousValue;
            _isRollingBack = false;
            App.MainWindow.ShowNotification($"开机自启动设置失败：{e.Message}", isInfo: false);
        }
    }

    [RelayCommand]
    private async Task RunUpdateActionAsync()
    {
        switch (UpdateService.Stage)
        {
            case AppUpdateStage.Available:
                await UpdateService.DownloadUpdateAsync();
                break;
            case AppUpdateStage.Failed when UpdateService.CanRetryDownload:
                await UpdateService.DownloadUpdateAsync();
                break;
            case AppUpdateStage.ReadyToRestart:
                await App.MainWindow.ApplyUpdateAndRestartAsync();
                break;
            case AppUpdateStage.Checking:
            case AppUpdateStage.Downloading:
            case AppUpdateStage.PreparingRestart:
                break;
            default:
                await UpdateService.CheckForUpdatesAsync(CheckBetaUpdate);
                break;
        }
    }

    [RelayCommand]
    private void CancelUpdate() => UpdateService.CancelDownload();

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
        if (_isLoading || _isRollingBack)
            return;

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
                var persistedValue = _settingsStore.PersistedRunAtStartup;
                try
                {
                    _startupRegistration.Apply(persistedValue);
                }
                catch (Exception rollbackException)
                {
                    Serilog.Log.Error(rollbackException, "Failed to restore startup registration after a save failure");
                }

                _isRollingBack = true;
                RunAtStartup = persistedValue;
                _appState.Settings.RunAtStartup = persistedValue;
                _isRollingBack = false;
                App.MainWindow.ShowNotification($"设置自动保存失败：{e.Message}", isInfo: false);
            }
        }
        finally
        {
            _saveGate.Release();
        }
    }
}
