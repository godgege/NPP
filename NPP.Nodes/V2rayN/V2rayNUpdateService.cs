using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Serilog;

namespace NPP.Nodes.V2rayN;

public sealed class V2rayNUpdateService
{
    private const string PackageMarker = ".npp-package.json";
    private static readonly HttpClient SharedHttp = new() { Timeout = Timeout.InfiniteTimeSpan };
    private static readonly JsonSerializerOptions PackageJson = new(JsonSerializerDefaults.Web);
    private static readonly EnumerationOptions PackageFiles = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly string _bundledDirectory;
    private readonly string _runtimeDirectory;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);
    private readonly object _fileGate = new();
    private string PendingDirectory => _runtimeDirectory + ".pending";
    private string RollbackDirectory => _runtimeDirectory + ".rollback";

    public V2rayNUpdateService(NodeClientPaths paths) : this(paths, SharedHttp) { }

    internal V2rayNUpdateService(NodeClientPaths paths, HttpClient http)
    {
        _bundledDirectory = Path.Combine(paths.ApplicationDirectory, "clients", "v2rayN");
        _runtimeDirectory = Path.Combine(paths.DataDirectory, "clients", "v2rayN");
        _http = http;
    }

    public Version? InstalledVersion
    {
        get
        {
            lock (_fileGate)
            {
                var version = ReadVersion(Path.Combine(_runtimeDirectory, "v2rayN.exe"));
                if (version is null) return null;
                try
                {
                    return HasRequiredFiles(_runtimeDirectory, ReadPackage(Path.Combine(_bundledDirectory, "package.json")).RequiredFiles)
                        ? version : null;
                }
                catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
                {
                    Log.Warning(exception, "Unable to validate the installed v2rayN runtime");
                    return null;
                }
            }
        }
    }

    public async Task EnsureAvailableAsync(CancellationToken cancellationToken, IProgress<V2rayNDownloadProgress>? progress = null)
    {
        await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await Task.Run(RollBackIncompleteUpdate, cancellationToken).ConfigureAwait(false);
            var package = ReadPackage(Path.Combine(_bundledDirectory, "package.json"));
            if (!Version.TryParse(package.Version, out var version))
                throw new InvalidDataException("v2rayN 客户端版本信息不完整。");
            if (!RequiresDownload(version))
                return;
            if (!Uri.TryCreate(package.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                package.Sha256 is null || !Regex.IsMatch(package.Sha256, "^[a-fA-F0-9]{64}$"))
                throw new InvalidDataException("v2rayN 下载信息不完整，请更新 NPP 后重试。");

            await DownloadCoreAsync(new V2rayNRelease(version, uri, package.Sha256), cancellationToken, progress)
                .ConfigureAwait(false);
        }
        finally { _downloadGate.Release(); }
    }

    public bool IsDownloadRequired
    {
        get
        {
            var package = ReadPackage(Path.Combine(_bundledDirectory, "package.json"));
            if (!Version.TryParse(package.Version, out var version))
                throw new InvalidDataException("v2rayN 客户端版本信息不完整。");
            return RequiresDownload(version);
        }
    }

    private bool RequiresDownload(Version requiredVersion)
    {
        if (InstalledVersion is { } installed && installed >= requiredVersion)
            return false;
        return PendingVersion is not { } pending || pending < requiredVersion;
    }

    public Version? PendingVersion
    {
        get
        {
            lock (_fileGate)
            {
                var version = ReadVersion(Path.Combine(PendingDirectory, "v2rayN.exe"));
                if (version is null) return null;
                try
                {
                    var package = ReadPackage(Path.Combine(PendingDirectory, PackageMarker));
                    var baseline = ReadPackage(Path.Combine(_bundledDirectory, "package.json"));
                    if (package.Version == version.ToString() && HasRequiredFiles(PendingDirectory, baseline.RequiredFiles) &&
                        package.RequiredFiles is { Length: > 0 } && baseline.RequiredFiles.All(file =>
                            package.RequiredFiles.Contains(file, StringComparer.OrdinalIgnoreCase))) return version;
                }
                catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log.Warning(exception, "Invalid pending client package {Path}", PendingDirectory);
                }
                return null;
            }
        }
    }

    internal async Task DownloadAsync(V2rayNRelease release, CancellationToken cancellationToken,
        IProgress<V2rayNDownloadProgress>? progress = null)
    {
        await _downloadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await DownloadCoreAsync(release, cancellationToken, progress).ConfigureAwait(false); }
        finally { _downloadGate.Release(); }
    }

    private async Task DownloadCoreAsync(V2rayNRelease release, CancellationToken cancellationToken,
        IProgress<V2rayNDownloadProgress>? progress)
    {
        if (PendingVersion is { } pending && pending >= release.Version)
            return;

        var staging = _runtimeDirectory + ".download-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            var zip = Path.Combine(staging, "v2rayN.zip");
            using (var response = await _http.GetAsync(release.DownloadUri, HttpCompletionOption.ResponseHeadersRead,
                       timeout.Token).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var archive = File.Create(zip);
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var total = response.Content.Headers.ContentLength;
                var buffer = new byte[81920];
                long received = 0;
                var clock = Stopwatch.StartNew();
                progress?.Report(new(0, total, "正在下载 v2rayN…"));
                int count;
                while ((count = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    await archive.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    received += count;
                    if (clock.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new(received, total, "正在下载 v2rayN…"));
                        clock.Restart();
                    }
                }
                progress?.Report(new(received, total, "正在校验下载包…"));
                archive.Position = 0;
                var digest = await SHA256.HashDataAsync(archive, timeout.Token).ConfigureAwait(false);
                if (!Convert.ToHexString(digest).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("v2rayN 下载包的 SHA-256 校验失败。");
            }

            progress?.Report(new(0, null, "正在解压并安装 v2rayN…"));
            await Task.Run(() => StagePackage(zip, release.Version, timeout.Token), timeout.Token)
                .ConfigureAwait(false);
        }
        finally
        {
            TryRemove(staging);
        }
    }

    private void StagePackage(string zip, Version version, CancellationToken cancellationToken)
    {
        var unpacked = Path.Combine(Path.GetDirectoryName(zip)!, "unpacked");
        ZipFile.ExtractToDirectory(zip, unpacked);
        var root = File.Exists(Path.Combine(unpacked, "v2rayN.exe")) ? unpacked
            : Directory.EnumerateDirectories(unpacked).SingleOrDefault(directory =>
                File.Exists(Path.Combine(directory, "v2rayN.exe")));
        if (root is null || ReadVersion(Path.Combine(root, "v2rayN.exe")) != version)
            throw new InvalidDataException("下载包中的 v2rayN 版本与发布信息不符。");

        var baseline = ReadPackage(Path.Combine(_bundledDirectory, "package.json"));
        if (!HasRequiredFiles(root, baseline.RequiredFiles))
            throw new InvalidDataException("下载包缺少 v2rayN 桌面版所需的组件。");

        // Client-owned gui directories come from the existing runtime, never the archive.
        foreach (var directory in Directory.EnumerateDirectories(root).Where(IsClientDataDirectory))
            Directory.Delete(directory, recursive: true);
        var files = ListFiles(root).Where(file => !IsNppMetadata(file)).ToArray();
        File.WriteAllText(Path.Combine(root, PackageMarker),
            JsonSerializer.Serialize(new Package(version.ToString(), baseline.RequiredFiles, files), PackageJson));

        lock (_fileGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var replaced = PendingDirectory + ".replaced-" + Guid.NewGuid().ToString("N");
            var hadPrevious = Directory.Exists(PendingDirectory);
            if (hadPrevious) MoveDirectory(PendingDirectory, replaced);
            try { MoveDirectory(root, PendingDirectory); }
            catch
            {
                if (hadPrevious && !Directory.Exists(PendingDirectory)) MoveDirectory(replaced, PendingDirectory);
                throw;
            }
            if (hadPrevious) TryRemove(replaced);
        }
    }

    internal bool ApplyPending(CancellationToken cancellationToken)
    {
        lock (_fileGate) return ApplyPendingCore(cancellationToken);
    }

    private bool ApplyPendingCore(CancellationToken cancellationToken)
    {
        var pending = PendingVersion;
        if (pending is null)
        {
            if (Directory.Exists(PendingDirectory)) TryRemove(PendingDirectory);
            return false;
        }
        if (pending <= InstalledVersion)
        {
            TryRemove(PendingDirectory);
            return false;
        }

        try
        {
            var package = ReadPackage(Path.Combine(PendingDirectory, PackageMarker));
            if (package.Version != pending.ToString() || !HasRequiredFiles(PendingDirectory, package.RequiredFiles))
                throw new InvalidDataException("待安装的 v2rayN 更新不完整。");
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
        {
            Log.Warning(exception, "Discarding incomplete v2rayN update {Path}", PendingDirectory);
            TryRemove(PendingDirectory);
            return false;
        }

        var previousMarker = Path.Combine(_runtimeDirectory, PackageMarker);
        var previous = ReadPackage(Path.Combine(_bundledDirectory, "package.json"));
        if (File.Exists(previousMarker))
        {
            try { previous = ReadPackage(previousMarker); }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
            {
                Log.Warning(exception, "Repairing v2rayN with an unreadable runtime package marker");
            }
        }
        var previousFiles = new HashSet<string>(previous.Files ?? previous.RequiredFiles,
            StringComparer.OrdinalIgnoreCase);
        foreach (var relative in Directory.Exists(_runtimeDirectory) ? ListFiles(_runtimeDirectory) : [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            var clientData = IsClientDataDirectory(relative.Split(Path.DirectorySeparatorChar)[0]);
            if (IsNppMetadata(relative) || (!clientData && previousFiles.Contains(relative)))
                continue;
            var target = Path.Combine(PendingDirectory, relative);
            if (File.Exists(target) && !clientData)
                continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(_runtimeDirectory, relative), target, overwrite: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var hadRuntime = Directory.Exists(_runtimeDirectory);
        if (hadRuntime) MoveDirectory(_runtimeDirectory, RollbackDirectory);
        try
        {
            MoveDirectory(PendingDirectory, _runtimeDirectory);
            return true;
        }
        catch
        {
            if (hadRuntime) MoveDirectory(RollbackDirectory, _runtimeDirectory);
            throw;
        }
    }

    internal void RollBackIncompleteUpdate()
    {
        lock (_fileGate) RollBackIncompleteUpdateCore();
    }

    private void RollBackIncompleteUpdateCore()
    {
        if (!Directory.Exists(RollbackDirectory))
            return;
        var failedRuntime = _runtimeDirectory + ".failed-" + Guid.NewGuid().ToString("N");
        if (Directory.Exists(_runtimeDirectory))
            MoveDirectory(_runtimeDirectory, failedRuntime);
        MoveDirectory(RollbackDirectory, _runtimeDirectory);
        TryRemove(failedRuntime);
    }

    internal void CompleteUpdate()
    {
        lock (_fileGate) CompleteUpdateCore();
    }

    private void CompleteUpdateCore()
    {
        if (!Directory.Exists(RollbackDirectory))
            return;
        var oldRuntime = _runtimeDirectory + ".old-" + Guid.NewGuid().ToString("N");
        MoveDirectory(RollbackDirectory, oldRuntime);
        TryRemove(oldRuntime);
    }

    private static Version? ReadVersion(string executable)
    {
        if (!File.Exists(executable))
            return null;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executable);
            return info.FileMajorPart > 0 ? new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) : null;
        }
        catch (IOException) when (!File.Exists(executable))
        {
            // The runtime may be swapping directories while the banner reads it.
            return null;
        }
    }

    private static Package ReadPackage(string path) =>
        JsonSerializer.Deserialize<Package>(File.ReadAllText(path), PackageJson)
        ?? throw new InvalidDataException("v2rayN 安装信息不完整。");

    private static bool HasRequiredFiles(string root, string[]? files) =>
        files is { Length: > 0 } && files.All(file => File.Exists(Path.Combine(root, file)));

    private static IEnumerable<string> ListFiles(string root) =>
        Directory.EnumerateFiles(root, "*", PackageFiles).Select(file => Path.GetRelativePath(root, file));

    private static bool IsNppMetadata(string relative) =>
        relative.Equals(PackageMarker, StringComparison.OrdinalIgnoreCase) ||
        relative.Equals("package.json", StringComparison.OrdinalIgnoreCase);

    private static bool IsClientDataDirectory(string name) =>
        Path.GetFileName(name).StartsWith("gui", StringComparison.OrdinalIgnoreCase);

    private static void MoveDirectory(string source, string destination)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Move(source, destination);
                return;
            }
            catch (Exception exception) when (attempt < 8 &&
                (exception is IOException or UnauthorizedAccessException) &&
                Directory.Exists(source) && !Directory.Exists(destination))
            {
                // Windows scanners can briefly hold a handle after an executable is copied or stopped.
                Thread.Sleep(150);
            }
        }
    }

    private static void TryRemove(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
        catch (Exception exception) { Log.Warning(exception, "Could not clean up v2rayN staging directory {Path}", directory); }
    }

    private sealed record Package(string Version, string[] RequiredFiles, string[]? Files, string? Url = null, string? Sha256 = null);
}

internal sealed record V2rayNRelease(Version Version, Uri DownloadUri, string Sha256);

public sealed record V2rayNDownloadProgress(long BytesReceived, long? TotalBytes, string Message)
{
    public double? Percentage => TotalBytes is > 0 ? Math.Clamp(BytesReceived * 100d / TotalBytes.Value, 0, 100) : null;
}
