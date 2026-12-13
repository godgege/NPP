using NPP.Configuration;
using NPP.Models;
using Windows.ApplicationModel;

namespace NPP.Services;

public sealed class StartupRegistrationService(ApplicationState state)
{
    public const string StartupArgument = "--startup";
    private const string TaskId = "NppStartup";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task InitializeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (PackageInstallation.HasMsiRegistration)
            {
                await Task.Run(() => MsiStartupTask.ReadOrChange(state, state.Settings.RunAtStartup));
                return;
            }
            if (!PackageInstallation.HasIdentity)
                return;
            // After first launch, Windows owns the packaged startup preference.
            var marker = Path.Combine(state.DataDirectory, ".startup-task-initialized");
            if (File.Exists(marker))
                return;
            await ReadOrChangePackagedAsync(state.Settings.RunAtStartup);
            File.WriteAllText(marker, "1");
        }
        finally { _gate.Release(); }
    }

    public async Task<StartupTaskState?> ReadOrChangeAsync(bool? enable = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (PackageInstallation.HasIdentity)
                return await ReadOrChangePackagedAsync(enable);
            if (PackageInstallation.HasMsiRegistration)
                return await Task.Run(() => MsiStartupTask.ReadOrChange(state, enable));
            return null;
        }
        finally { _gate.Release(); }
    }

    private static async Task<StartupTaskState> ReadOrChangePackagedAsync(bool? enable)
    {
        var task = await StartupTask.GetAsync(TaskId);
        if (enable == true && task.State == StartupTaskState.Disabled)
            return await task.RequestEnableAsync();
        if (enable == false && task.State == StartupTaskState.Enabled)
            task.Disable();
        return task.State;
    }
}
