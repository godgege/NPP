using NPP.Configuration;
using NPP.Crash;
using NPP.Services;

namespace NPP.ViewModels;

public sealed class LogViewModel
{
    private readonly SessionLogFiles _files;
    private readonly CrashLogFiles _crashLogs;

    internal LogViewModel(SessionLogFiles files, CrashLogFiles crashLogs)
    {
        _files = files;
        _crashLogs = crashLogs;
    }

    public string LogDirectory => _files.DirectoryPath;
    internal string CrashLogDirectory => _crashLogs.DirectoryPath;
    internal string? FindLatestLogFile() => _files.FindLatestFile();

    internal LogSnapshot? ReadSnapshot(bool includeProcessEvents, bool issuesOnly, long previousVersion, string query) =>
        App.UiLogSink?.ReadSnapshot(includeProcessEvents, issuesOnly, previousVersion, query);
}
