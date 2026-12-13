using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;
using NPP.Models;
using Windows.ApplicationModel;
using ScheduledTask = Microsoft.Win32.TaskScheduler.Task;

namespace NPP.Services;

internal static class MsiStartupTask
{
    public static StartupTaskState ReadOrChange(ApplicationState state, bool? enable)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("无法获取当前 Windows 用户 SID。");
        var account = string.IsNullOrWhiteSpace(identity.Name) ? sid.Value : identity.Name;
        var name = $"NPP Startup - {sid.Value}";

        using var service = new TaskService();
        using var task = service.GetTask(name);
        var active = IsRegistered(task, state, sid, account);
        if (enable is null)
            return active ? StartupTaskState.Enabled : StartupTaskState.Disabled;

        using var folder = service.RootFolder;
        if (enable.Value && !active)
        {
            using var definition = CreateDefinition(service, state, account);
            using var registration = folder.RegisterTaskDefinition(name, definition, TaskCreation.CreateOrUpdate,
                account, password: null, TaskLogonType.InteractiveToken);
        }
        else if (!enable.Value && task is not null)
        {
            folder.DeleteTask(name, exceptionOnNotExists: false);
        }

        using var previous = service.GetTask("NPP Startup");
        if (previous is not null)
        {
            using var definition = previous.Definition;
            if (definition.RegistrationInfo.Author == "NPP" && IsCurrentUser(definition.Principal.UserId, sid, account))
                folder.DeleteTask(previous.Name, exceptionOnNotExists: false);
        }
        using var run = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", writable: true);
        run?.DeleteValue("NPP", throwOnMissingValue: false);

        return enable.Value ? StartupTaskState.Enabled : StartupTaskState.Disabled;
    }

    private static TaskDefinition CreateDefinition(TaskService service, ApplicationState state, string account)
    {
        var definition = service.NewTask();
        definition.RegistrationInfo.Author = "NPP";
        definition.RegistrationInfo.Description = "以最高权限在当前用户登录时启动 NPP。";
        definition.Principal.UserId = account;
        definition.Principal.LogonType = TaskLogonType.InteractiveToken;
        definition.Principal.RunLevel = TaskRunLevel.Highest;
        definition.Triggers.Add(new LogonTrigger { UserId = account });
        definition.Actions.Add(new ExecAction(state.ExecutablePath, StartupRegistrationService.StartupArgument, state.ApplicationDirectory));
        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        definition.Settings.IdleSettings.StopOnIdleEnd = false;
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        definition.Settings.StartWhenAvailable = true;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.Compatibility = TaskCompatibility.V2_1;
        return definition;
    }

    private static bool IsRegistered(ScheduledTask? task, ApplicationState state, SecurityIdentifier sid, string account)
    {
        if (task is null || !task.Enabled)
            return false;

        using var definition = task.Definition;
        return definition.Actions.Count == 1 &&
            definition.Actions[0] is ExecAction action &&
            definition.Triggers.Count == 1 &&
            definition.Triggers[0] is LogonTrigger trigger &&
            trigger.Enabled &&
            definition.Principal.RunLevel == TaskRunLevel.Highest &&
            definition.Principal.LogonType == TaskLogonType.InteractiveToken &&
            IsCurrentUser(definition.Principal.UserId, sid, account) &&
            IsCurrentUser(trigger.UserId, sid, account) &&
            PathsEqual(action.Path, state.ExecutablePath) &&
            string.Equals(action.Arguments?.Trim(), StartupRegistrationService.StartupArgument, StringComparison.Ordinal) &&
            PathsEqual(action.WorkingDirectory, state.ApplicationDirectory);
    }

    private static bool IsCurrentUser(string? user, SecurityIdentifier sid, string account)
    {
        if (string.IsNullOrWhiteSpace(user))
            return false;
        if (user.Equals(sid.Value, StringComparison.OrdinalIgnoreCase) || user.Equals(account, StringComparison.OrdinalIgnoreCase))
            return true;
        try { return sid.Equals(new NTAccount(user).Translate(typeof(SecurityIdentifier))); }
        catch (IdentityNotMappedException) { return false; }
    }

    private static bool PathsEqual(string? candidate, string expected)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return false;
        try
        {
            var path = Path.GetFullPath(Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"')));
            return path.Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
