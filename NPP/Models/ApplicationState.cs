using NPP.Configuration;

namespace NPP.Models;

public sealed class ApplicationState(string applicationDirectory, string executablePath, string dataDirectory)
{
    public string ApplicationDirectory { get; } = Path.GetFullPath(applicationDirectory);
    public string ExecutablePath { get; } = Path.GetFullPath(executablePath);
    public string DataDirectory { get; } = Path.GetFullPath(dataDirectory);
    public AppSettings Settings { get; set; } = new();
}
