using NPP.Configuration;
using NPP.Models;
using Windows.ApplicationModel;

namespace NPP.Services;

public sealed class StartupRegistrationService
{
    public const string StartupArgument = "--startup";
    private const string TaskId = "NppStartup";

    // This preference belongs to Windows after first launch, including changes made in Task Manager.
    public async Task InitializeAsync(ApplicationState state)
    {
        if (!PackageInstallation.HasIdentity)
            return;

        var marker = Path.Combine(state.DataDirectory, ".startup-task-initialized");
        if (File.Exists(marker))
            return;
        await ReadOrChangeAsync(state.Settings.RunAtStartup);
        File.WriteAllText(marker, "1");
    }

    public async Task<StartupTaskState?> ReadOrChangeAsync(bool? enable = null)
    {
        if (!PackageInstallation.HasIdentity)
            return null;
        var task = await StartupTask.GetAsync(TaskId);
        if (enable == true && task.State == StartupTaskState.Disabled)
            return await task.RequestEnableAsync();
        if (enable == false && task.State == StartupTaskState.Enabled)
            task.Disable();
        return task.State;
    }
}
