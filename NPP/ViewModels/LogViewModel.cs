using NPP.Models;
using NPP.Services;

namespace NPP.ViewModels;

public sealed class LogViewModel
{
    private readonly string _logFilePattern;

    public LogViewModel(ApplicationState context)
    {
        var logPath = Path.Combine(context.DataDirectory, ApplicationState.LogFile);
        LogDirectory = Path.GetDirectoryName(logPath)!;
        _logFilePattern = Path.GetFileNameWithoutExtension(logPath) + "*" + Path.GetExtension(logPath);
    }

    public string LogDirectory { get; }

    internal LogSnapshot? ReadSnapshot(bool includeProcessEvents, long previousVersion, string query) =>
        App.UiLogSink?.ReadSnapshot(includeProcessEvents, previousVersion, query);

    internal string? FindLatestLogFile()
    {
        var directory = new DirectoryInfo(LogDirectory);
        return !directory.Exists ? null : directory.EnumerateFiles(_logFilePattern)
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault()?.FullName;
    }
}
