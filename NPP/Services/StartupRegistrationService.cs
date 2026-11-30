using NPP.Models;
using System.Security.Principal;
using Microsoft.Win32;
using Microsoft.Win32.TaskScheduler;

namespace NPP.Services;

public sealed class StartupRegistrationService
{
    private const string RegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string CurrentTaskNamePrefix = "NPP Startup";

    private static readonly string[] PreviousRegistryValueNames = ["NPP"];
    private static readonly string[] PreviousTaskNames = ["NPP Startup"];

    public const string StartupArgument = "--startup";

    private readonly ApplicationState _appState;
    private readonly string _currentUserAccount;
    private readonly string _currentUserSid;
    private readonly string _taskName;

    public StartupRegistrationService(ApplicationState appState)
    {
        _appState = appState;

        using var identity = WindowsIdentity.GetCurrent();
        _currentUserSid = identity.User?.Value
                          ?? throw new InvalidOperationException("无法获取当前 Windows 用户 SID。");
        _currentUserAccount = string.IsNullOrWhiteSpace(identity.Name)
            ? _currentUserSid
            : identity.Name;
        _taskName = $"{CurrentTaskNamePrefix} - {_currentUserSid}";
    }

    public bool IsRegistered
    {
        get
        {
            using var task = TaskService.Instance.GetTask(_taskName);
            if (task is null || !task.Enabled)
                return false;

            var definition = task.Definition;
            var action = definition.Actions.OfType<ExecAction>().SingleOrDefault();
            var trigger = definition.Triggers.OfType<LogonTrigger>().SingleOrDefault();

            return action is not null &&
                   trigger is not null &&
                   definition.Actions.Count == 1 &&
                   definition.Triggers.Count == 1 &&
                   definition.Principal.RunLevel == TaskRunLevel.Highest &&
                   definition.Principal.LogonType == TaskLogonType.InteractiveToken &&
                   IsCurrentUser(definition.Principal.UserId) &&
                   IsCurrentUser(trigger.UserId) &&
                   PathsEqual(action.Path, _appState.ExecutablePath) &&
                   string.Equals(action.Arguments?.Trim(), StartupArgument, StringComparison.Ordinal) &&
                   PathsEqual(action.WorkingDirectory, _appState.ApplicationDirectory);
        }
    }

    public void Apply(bool enabled)
    {
        if (enabled)
        {
            // Keep the previous registration intact until the replacement has
            // been created successfully, so a transient Task Scheduler error
            // cannot silently remove the user's only startup path.
            RegisterOrUpdateTask();
            CleanupPreviousRunEntries();
            CleanupPreviousTasks();
            return;
        }

        DeleteTask(_taskName);
        CleanupPreviousRunEntries();
        CleanupPreviousTasks();
    }

    public void Reconcile(bool enabled)
    {
        if (!enabled)
        {
            DeleteTask(_taskName);
            CleanupPreviousRunEntries();
            CleanupPreviousTasks();
            return;
        }

        if (!IsRegistered)
            RegisterOrUpdateTask();

        CleanupPreviousRunEntries();
        CleanupPreviousTasks();
    }

    private void RegisterOrUpdateTask()
    {
        using var definition = TaskService.Instance.NewTask();
        definition.RegistrationInfo.Author = "NPP";
        definition.RegistrationInfo.Description = "以最高权限在当前用户登录时启动 NPP。";

        definition.Principal.UserId = _currentUserAccount;
        definition.Principal.LogonType = TaskLogonType.InteractiveToken;
        definition.Principal.RunLevel = TaskRunLevel.Highest;

        definition.Triggers.Add(new LogonTrigger
        {
            UserId = _currentUserAccount
        });
        definition.Actions.Add(new ExecAction(
            _appState.ExecutablePath,
            StartupArgument,
            _appState.ApplicationDirectory));

        definition.Settings.AllowDemandStart = true;
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.ExecutionTimeLimit = TimeSpan.Zero;
        definition.Settings.IdleSettings.RestartOnIdle = false;
        definition.Settings.IdleSettings.StopOnIdleEnd = false;
        definition.Settings.MultipleInstances = TaskInstancesPolicy.IgnoreNew;
        definition.Settings.RunOnlyIfIdle = false;
        definition.Settings.StartWhenAvailable = true;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.Settings.Compatibility = TaskCompatibility.V2_1;

        TaskService.Instance.RootFolder.RegisterTaskDefinition(
            _taskName,
            definition,
            TaskCreation.CreateOrUpdate,
            _currentUserAccount,
            password: null,
            TaskLogonType.InteractiveToken);
    }

    private static void CleanupPreviousRunEntries()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RegistryPath, writable: true);
        if (key is null)
            return;

        foreach (var valueName in PreviousRegistryValueNames)
            key.DeleteValue(valueName, throwOnMissingValue: false);
    }

    private static void CleanupPreviousTasks()
    {
        foreach (var taskName in PreviousTaskNames)
            DeleteTask(taskName);
    }

    private static void DeleteTask(string taskName)
    {
        TaskService.Instance.RootFolder.DeleteTask(taskName, exceptionOnNotExists: false);
    }

    private bool IsCurrentUser(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return false;

        if (string.Equals(userId, _currentUserSid, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(userId, _currentUserAccount, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            var sid = new NTAccount(userId)
                .Translate(typeof(SecurityIdentifier)) as SecurityIdentifier;
            return string.Equals(sid?.Value, _currentUserSid, StringComparison.OrdinalIgnoreCase);
        }
        catch (IdentityNotMappedException)
        {
            return false;
        }
    }

    private static bool PathsEqual(string? left, string right)
    {
        if (string.IsNullOrWhiteSpace(left))
            return false;

        try
        {
            var leftPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(left.Trim().Trim('"')));
            var rightPath = Path.GetFullPath(Environment.ExpandEnvironmentVariables(right.Trim().Trim('"')));
            return leftPath.Equals(rightPath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
