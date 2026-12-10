using System.Text;

namespace NPP.Crash;

internal sealed class CrashLogFiles(string dataDirectory)
{
    public string DirectoryPath { get; } = Path.Combine(dataDirectory, "crash");

    public void Write(int processId, long processStart, DateTimeOffset time, string version, string source, string details)
    {
        var directory = Directory.CreateDirectory(DirectoryPath);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("崩溃日志目录是重解析点。");

        // The Windows crash event uses the same PID and creation time as the live process.
        var path = Path.Combine(DirectoryPath, $"crash-{processId:X}-{processStart:X}.log");
        var report = $"""
            Time: {time:O}
            NPP version: {version}
            Process ID: {processId}
            Source: {source}

            {details}
            """;
        var bytes = Encoding.UTF8.GetBytes(report);

        FileStream file;
        try { file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read); }
        catch (IOException) when (File.Exists(path)) { return; }

        using (file)
        {
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        }
    }
}
