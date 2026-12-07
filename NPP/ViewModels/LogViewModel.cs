using NPP.Configuration;
using NPP.Services;

namespace NPP.ViewModels;

public sealed class LogViewModel
{
    private readonly SessionLogFiles _files;

    internal LogViewModel(SessionLogFiles files) => _files = files;

    public string LogDirectory => _files.DirectoryPath;
    internal string? FindLatestLogFile() => _files.FindLatestFile();

    internal LogSnapshot? ReadSnapshot(bool includeProcessEvents, bool issuesOnly, long previousVersion, string query) =>
        App.UiLogSink?.ReadSnapshot(includeProcessEvents, issuesOnly, previousVersion, query);
}
