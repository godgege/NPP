using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace NPP.Services;

internal sealed record ApplicationLaunchTarget(
    string ExecutablePath,
    string? AppUserModelId = null,
    string? ShortcutPath = null);

internal static class ApplicationLaunchService
{
    private const int MaximumAppUserModelIdLength = 130;
    private const int ShellWindowClassDesktop = 8;
    private const int ShellWindowNeedDispatch = 1;
    private const int ShowNormal = 1;
    private static readonly TimeSpan CloseTimeout = TimeSpan.FromSeconds(15);

    public static bool IsRunning(ApplicationLaunchTarget target) => IsRunning(target, GetExecutablePath(target));

    private static bool IsRunning(ApplicationLaunchTarget target, string executablePath)
    {
        var processes = FindProcesses(target, executablePath);
        try
        {
            return processes.Any(process => !process.HasExited);
        }
        finally
        {
            processes.ForEach(process => process.Dispose());
        }
    }

    public static void Start(ApplicationLaunchTarget target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executablePath = GetExecutablePath(target);
        if (IsRunning(target, executablePath))
            return;

        var (launchPath, workingDirectory) = GetLaunchLocation(target, executablePath);
        RunFromDesktopShell(launchPath, workingDirectory, cancellationToken);
    }

    public static async Task RestartAsync(ApplicationLaunchTarget target, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var executablePath = GetExecutablePath(target);
        _ = GetLaunchLocation(target, executablePath);

        var processes = FindProcesses(target, executablePath);
        try
        {
            if (processes.Any(process => process.Id == Environment.ProcessId))
                throw new InvalidOperationException("NPP cannot restart itself from the application list.");

            var closeRequested = false;
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!process.HasExited && process.CloseMainWindow())
                    closeRequested = true;
            }

            if (!closeRequested && processes.Any(process => !process.HasExited))
                throw new InvalidOperationException("No application window could be closed.");

            using var closeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            closeCancellation.CancelAfter(CloseTimeout);
            try
            {
                await Task.WhenAll(processes.Select(process => process.WaitForExitAsync(closeCancellation.Token)));
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The application did not close before the restart timeout.");
            }
        }
        finally
        {
            processes.ForEach(process => process.Dispose());
        }

        Start(target, cancellationToken);
    }

    private static string GetExecutablePath(ApplicationLaunchTarget target)
    {
        if (!Path.IsPathFullyQualified(target.ExecutablePath) ||
            !string.Equals(Path.GetExtension(target.ExecutablePath), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The application target must be an absolute executable path.", nameof(target));
        }

        return Path.GetFullPath(target.ExecutablePath);
    }

    private static (string LaunchPath, string WorkingDirectory) GetLaunchLocation(
        ApplicationLaunchTarget target, string executablePath)
    {
        if (target.AppUserModelId is { } appUserModelId)
        {
            var separator = appUserModelId.IndexOf('!');
            if (appUserModelId.Length >= MaximumAppUserModelIdLength ||
                separator <= 0 || separator == appUserModelId.Length - 1 || separator != appUserModelId.LastIndexOf('!') ||
                appUserModelId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-' or '!')))
            {
                throw new ArgumentException("The package application ID is invalid.", nameof(target));
            }

            return ($@"shell:AppsFolder\{appUserModelId}", string.Empty);
        }

        if (target.ShortcutPath is { } shortcutPath)
        {
            if (!Path.IsPathFullyQualified(shortcutPath) ||
                !string.Equals(Path.GetExtension(shortcutPath), ".lnk", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The application shortcut must be an absolute shortcut path.", nameof(target));
            }

            if (!File.Exists(shortcutPath))
                throw new FileNotFoundException("The application shortcut could not be found.", shortcutPath);

            return (shortcutPath, string.Empty);
        }

        if (!File.Exists(executablePath))
            throw new FileNotFoundException("The application executable could not be found.", executablePath);

        return (executablePath, Path.GetDirectoryName(executablePath)!);
    }

    private static List<Process> FindProcesses(ApplicationLaunchTarget target, string executablePath)
    {
        using var currentProcess = Process.GetCurrentProcess();
        var sessionId = currentProcess.SessionId;
        var matches = new List<Process>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executablePath)))
        {
            if (MatchesProcess(process, sessionId, executablePath, target.AppUserModelId))
                matches.Add(process);
            else
                process.Dispose();
        }

        return matches;
    }

    private static bool MatchesProcess(Process process, int sessionId, string executablePath, string? appUserModelId)
    {
        try
        {
            if (process.SessionId != sessionId)
                return false;

            // Keep the verified process open until we are done with it so its
            // ID cannot be reused between checking its identity and closing it.
            var processHandle = process.SafeHandle;
            if (appUserModelId is not null)
            {
                var length = (uint)MaximumAppUserModelIdLength;
                var processAppUserModelId = new StringBuilder(MaximumAppUserModelIdLength);
                if (GetApplicationUserModelId(processHandle, ref length, processAppUserModelId) == 0)
                    return string.Equals(appUserModelId, processAppUserModelId.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(executablePath, process.MainModule?.FileName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            // The process may exit or become inaccessible before we can verify its identity.
            return false;
        }
    }

    private static void RunFromDesktopShell(string launchPath, string workingDirectory, CancellationToken cancellationToken)
    {
        object? shell = null;
        object? shellWindows = null;
        object? desktop = null;
        object? document = null;
        object? desktopShell = null;

        try
        {
            // NPP runs elevated. Use the current desktop's Explorer instance to
            // give ordinary applications the same privileges as a Start menu launch.
            var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(shellType);
            shellWindows = ((dynamic)shell!).Windows();
            object location = 0;
            object? root = null;
            int desktopWindow;
            desktop = ((dynamic)shellWindows!).FindWindowSW(
                ref location, ref root, ShellWindowClassDesktop, out desktopWindow, ShellWindowNeedDispatch);
            if (desktop is null)
                throw new InvalidOperationException("The Windows desktop shell is unavailable.");

            document = ((dynamic)desktop).Document;
            desktopShell = ((dynamic)document!).Application;
            cancellationToken.ThrowIfCancellationRequested();
            ((dynamic)desktopShell!).ShellExecute(launchPath, string.Empty, workingDirectory, "open", ShowNormal);
        }
        finally
        {
            ReleaseComObject(desktopShell);
            ReleaseComObject(document);
            ReleaseComObject(desktop);
            ReleaseComObject(shellWindows);
            ReleaseComObject(shell);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
            Marshal.ReleaseComObject(value);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(
        SafeProcessHandle process, ref uint applicationUserModelIdLength, StringBuilder applicationUserModelId);
}
