using System.Diagnostics;
using System.Text.Json;
using Serilog;

namespace NPP.Nodes.V2rayN;

public sealed class V2rayNUpdateService
{
    private const string PackageMarker = ".npp-package.json";
    private static readonly JsonSerializerOptions PackageJson = new(JsonSerializerDefaults.Web);
    private static readonly EnumerationOptions PackageFiles = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    private readonly string _bundledDirectory;
    private readonly string _runtimeDirectory;
    private readonly SemaphoreSlim _installGate = new(1, 1);
    private readonly object _fileGate = new();
    private bool _activationPending;
    private string RollbackDirectory => _runtimeDirectory + ".rollback";

    public V2rayNUpdateService(NodeClientPaths paths)
    {
        _bundledDirectory = Path.Combine(paths.ApplicationDirectory, "clients", "v2rayN");
        _runtimeDirectory = Path.Combine(paths.DataDirectory, "clients", "v2rayN");
    }

    public Version? InstalledVersion
    {
        get
        {
            lock (_fileGate)
            {
                try { return ReadInstalledVersion(ReadBundledPackage()); }
                catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
                {
                    Log.Warning(exception, "Unable to validate the installed v2rayN runtime");
                    return null;
                }
            }
        }
    }

    public async Task<bool> EnsureAvailableAsync(CancellationToken cancellationToken)
    {
        await _installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => InstallIfNeeded(cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally { _installGate.Release(); }
    }

    private bool InstallIfNeeded(CancellationToken cancellationToken)
    {
        Package bundle;
        Version bundledVersion;
        lock (_fileGate)
        {
            // A backup from an interrupted process must be restored. A swap made
            // by this instance stays active until the client confirms startup.
            if (!_activationPending)
                RollBackIncompleteUpdateCore();

            bundle = ReadBundledPackage();
            if (!Version.TryParse(bundle.Version, out var version))
                throw new InvalidDataException("v2rayN 内置版本信息不完整。");
            bundledVersion = version;

            if (ReadInstalledVersion(bundle) is { } installed && installed >= bundledVersion)
                return false;

            if (_activationPending)
                throw new InvalidOperationException("v2rayN 正在确认本地安装。");
        }

        if (ReadVersion(Path.Combine(_bundledDirectory, "v2rayN.exe")) != bundledVersion ||
            !HasRequiredFiles(_bundledDirectory, bundle.RequiredFiles))
            throw new InvalidDataException("内置 v2rayN 客户端不完整或版本不符，请重新安装 NPP。");

        var staging = _runtimeDirectory + ".install-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            var files = ListFiles(_bundledDirectory)
                .Where(file => !IsNppMetadata(file) && !IsClientDataFile(file))
                .ToArray();
            foreach (var relative in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CopyFile(_bundledDirectory, staging, relative, overwrite: false);
            }

            if (!HasRequiredFiles(staging, bundle.RequiredFiles))
                throw new InvalidDataException("复制的 v2rayN 客户端不完整。");

            CopyUserData(staging, bundle, cancellationToken);
            File.WriteAllText(Path.Combine(staging, PackageMarker),
                JsonSerializer.Serialize(new Package(bundledVersion.ToString(), bundle.RequiredFiles, files), PackageJson));

            lock (_fileGate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var hadRuntime = Directory.Exists(_runtimeDirectory);
                if (hadRuntime)
                    MoveDirectory(_runtimeDirectory, RollbackDirectory);
                try
                {
                    MoveDirectory(staging, _runtimeDirectory);
                    _activationPending = true;
                    return true;
                }
                catch
                {
                    if (hadRuntime)
                        MoveDirectory(RollbackDirectory, _runtimeDirectory);
                    throw;
                }
            }
        }
        finally { TryRemove(staging); }
    }

    private void CopyUserData(string staging, Package bundle, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_runtimeDirectory))
            return;

        var previous = bundle;
        var marker = Path.Combine(_runtimeDirectory, PackageMarker);
        if (File.Exists(marker))
        {
            try { previous = ReadPackage(marker); }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException)
            {
                Log.Warning(exception, "Repairing v2rayN with an unreadable runtime package marker");
            }
        }

        var previousFiles = new HashSet<string>(previous.Files ?? bundle.RequiredFiles,
            StringComparer.OrdinalIgnoreCase);
        foreach (var relative in ListFiles(_runtimeDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsNppMetadata(relative)) continue;
            var clientData = IsClientDataFile(relative);
            if (!clientData && (previousFiles.Contains(relative) || File.Exists(Path.Combine(staging, relative))))
                continue;

            CopyFile(_runtimeDirectory, staging, relative, overwrite: clientData);
        }
    }

    private static void CopyFile(string sourceDirectory, string targetDirectory, string relativePath, bool overwrite)
    {
        var target = Path.Combine(targetDirectory, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(Path.Combine(sourceDirectory, relativePath), target, overwrite);
    }

    internal void RollBackIncompleteUpdate()
    {
        lock (_fileGate)
        {
            RollBackIncompleteUpdateCore();
            _activationPending = false;
        }
    }

    private void RollBackIncompleteUpdateCore()
    {
        if (!Directory.Exists(RollbackDirectory))
            return;

        var hadRuntime = Directory.Exists(_runtimeDirectory);
        var failedRuntime = _runtimeDirectory + ".failed-" + Guid.NewGuid().ToString("N");
        if (hadRuntime)
            MoveDirectory(_runtimeDirectory, failedRuntime);
        try { MoveDirectory(RollbackDirectory, _runtimeDirectory); }
        catch
        {
            if (hadRuntime && !Directory.Exists(_runtimeDirectory))
                MoveDirectory(failedRuntime, _runtimeDirectory);
            throw;
        }
        TryRemove(failedRuntime);
    }

    internal void CompleteUpdate()
    {
        lock (_fileGate)
        {
            if (Directory.Exists(RollbackDirectory))
            {
                var oldRuntime = _runtimeDirectory + ".old-" + Guid.NewGuid().ToString("N");
                MoveDirectory(RollbackDirectory, oldRuntime);
                TryRemove(oldRuntime);
            }
            _activationPending = false;
        }
    }

    private Package ReadBundledPackage() => ReadPackage(Path.Combine(_bundledDirectory, "package.json"));

    private Version? ReadInstalledVersion(Package bundle)
    {
        var version = ReadVersion(Path.Combine(_runtimeDirectory, "v2rayN.exe"));
        return version != null && HasRequiredFiles(_runtimeDirectory, bundle.RequiredFiles) ? version : null;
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

    private static bool IsClientDataFile(string relative)
    {
        var separator = relative.IndexOf(Path.DirectorySeparatorChar);
        return separator >= 0 &&
               relative.AsSpan(0, separator).StartsWith("gui", StringComparison.OrdinalIgnoreCase);
    }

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

    private sealed record Package(string Version, string[] RequiredFiles, string[]? Files);
}
