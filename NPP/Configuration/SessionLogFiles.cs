using System.Text.RegularExpressions;
using Serilog;
using Serilog.Events;

namespace NPP.Configuration;

internal sealed class SessionLogFiles(string dataDirectory)
{
    private const int FileSizeLimit = 5 * 1024 * 1024;
    private static readonly Regex NppLogName = new(
        @"\Aapplication(?:[0-9]{8}|-session-[0-9a-f]{32}(?:_[0-9]{3,})?)?\.log\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly EnumerationOptions LogFileOptions = new()
    {
        AttributesToSkip = FileAttributes.ReparsePoint,
        IgnoreInaccessible = false
    };

    private readonly string _sessionName = $"application-session-{Guid.NewGuid():N}";
    public string DirectoryPath { get; } = Path.Combine(dataDirectory, "logging");

    public void AddFileSink(LoggerConfiguration configuration)
    {
        var directory = Directory.CreateDirectory(DirectoryPath);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("日志目录是重解析点。");

        var path = Path.Combine(DirectoryPath, _sessionName + ".log");
        using (File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { }
        configuration.WriteTo.File(path, restrictedToMinimumLevel: LogEventLevel.Information,
            fileSizeLimitBytes: FileSizeLimit, rollOnFileSizeLimit: true, retainedFileCountLimit: 2,
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz}][{Level:u3}] {Message:lj}{NewLine}{Exception}");
    }

    public string? FindLatestFile() => EnumerateFiles(_sessionName + "*.log")
        .OrderByDescending(file => file.LastWriteTimeUtc)
        .ThenByDescending(file => file.Name.Length)
        .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault()?.FullName;

    public void DeletePreviousLogs()
    {
        try
        {
            foreach (var file in EnumerateFiles("application*.log"))
            {
                if (file.Name.StartsWith(_sessionName, StringComparison.OrdinalIgnoreCase)) continue;
                try { file.Delete(); }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Log.Warning(exception, "无法删除旧 NPP 日志 {Path}", file.FullName);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning(exception, "无法扫描旧 NPP 日志目录 {Path}", DirectoryPath);
        }
    }

    private IEnumerable<FileInfo> EnumerateFiles(string pattern)
    {
        var directory = new DirectoryInfo(DirectoryPath);
        return directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) == 0
            ? directory.EnumerateFiles(pattern, LogFileOptions).Where(file => NppLogName.IsMatch(file.Name))
            : [];
    }
}
