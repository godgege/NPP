using NPP.Configuration;
using NPP.Models;

namespace NPP.Services;

public sealed class StartupRegistrationService(ApplicationState state)
{
    public const string StartupArgument = "--startup";
    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task InitializeAsync() => ReadOrChangeAsync(state.Settings.RunAtStartup);

    public async Task<bool?> ReadOrChangeAsync(bool? enable = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (!MsiInstallation.IsRegistered)
                return null;
            return await Task.Run(() => MsiStartupTask.ReadOrChange(state, enable));
        }
        finally { _gate.Release(); }
    }
}
