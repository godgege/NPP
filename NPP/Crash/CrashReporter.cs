using System.Diagnostics;
using NPP.Configuration;
using NPP.Models;

namespace NPP.Crash;

internal static class CrashReporter
{
    private static int _writingReport;

    public static void RegisterProcessHandler()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.IsTerminating)
                Record("AppDomain.UnhandledException", args.ExceptionObject);
        };
    }

    public static void Record(string source, object? error)
    {
        if (Interlocked.Exchange(ref _writingReport, 1) != 0)
            return;

        try
        {
            var assembly = typeof(CrashReporter).Assembly;
            var executable = Environment.ProcessPath ?? assembly.Location;
            var dataDirectory = ApplicationData.Resolve(Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory,
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), PackageInstallation.LocalStateDirectory);
            using var process = Process.GetCurrentProcess();
            new CrashLogFiles(dataDirectory).Write(process.Id, process.StartTime.ToFileTimeUtc(), DateTimeOffset.Now,
                ApplicationVersion.FromAssembly(assembly).CompactText, source, error?.ToString() ?? "No exception details.");
        }
        catch
        {
            // Reporting must leave the original exception and termination behavior intact.
            Volatile.Write(ref _writingReport, 0);
        }
    }
}
