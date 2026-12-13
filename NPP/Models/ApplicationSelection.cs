using NPP.Routing;

namespace NPP.Models;

public enum ApplicationTargetKind
{
    InstalledApplication,
    Directory,
    Executable
}

// 发现、勾选和升级共用同一套路径与身份判定。
internal static class ApplicationSelection
{
    internal const string AppSourcePrefix = "app|";
    internal const string DirectorySourcePrefix = "directory|";
    internal const string FileSourcePrefix = "file|";

    internal static string CreateAppSourceKey(string installPath) => AppSourcePrefix + NormalizePath(installPath);

    internal static string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
        }
        catch
        {
            return path.Trim();
        }
    }

    internal static (ApplicationTargetKind Kind, string Path) GetTargetLocation(string sourceKey)
    {
        if (sourceKey.StartsWith(DirectorySourcePrefix, StringComparison.OrdinalIgnoreCase))
            return (ApplicationTargetKind.Directory, sourceKey[DirectorySourcePrefix.Length..]);
        if (sourceKey.StartsWith(FileSourcePrefix, StringComparison.OrdinalIgnoreCase))
            return (ApplicationTargetKind.Executable, sourceKey[FileSourcePrefix.Length..]);
        return (ApplicationTargetKind.InstalledApplication,
            sourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase)
                ? sourceKey[AppSourcePrefix.Length..] : sourceKey);
    }

    internal static InstalledApp? FindApplicationByIdentity(
        IReadOnlyList<InstalledApp> apps, IReadOnlyList<string> identities)
    {
        InstalledApp? result = null;
        foreach (var identity in identities)
        {
            var matches = apps.Where(app => app.IdentityKeys.Contains(identity)).Take(2).ToArray();
            if (matches.Length != 1)
                continue;
            if (result != null && !ReferenceEquals(result, matches[0]))
                return null;
            result = matches[0];
        }
        return result;
    }

    internal static string? GetDeclaredExecutablePath(InstalledApp app) =>
        app.ExePath is { } path &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
        IsWithinInstallPath(NormalizePath(app.InstallPath), path) ? path : null;

    internal static string? GetExpectedExecutableName(string oldRoot, IReadOnlyList<string>? oldPaths,
        string? savedName, string? declaredExecutable)
    {
        var currentName = Path.GetFileName(declaredExecutable);
        if (savedName != null)
            return currentName == null || savedName.Equals(currentName, StringComparison.OrdinalIgnoreCase)
                ? savedName : null;

        // Codex 升级曾更换整个安装目录。先唯一定位应用，再用它声明的主 EXE 核对旧路径末尾的文件名。
        // 早期配置只保存选中的路径，旧文件即使已被更新器删除，也能从字符串取名。目录外的助手不参与核对。
        return currentName != null && oldPaths?.Any(path =>
            IsWithinInstallPath(oldRoot, path) &&
            currentName.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) == true
            ? currentName : null;
    }

    internal static bool IsWithinInstallPath(string root, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return Path.IsPathFullyQualified(path) &&
               NormalizePath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static ApplicationRoutingRule DirectoryRule(string root, IEnumerable<string> previous, string? primary = null)
    {
        var files = previous.Where(path => !IsWithinInstallPath(root, path) &&
            Path.IsPathFullyQualified(path) && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
        if (primary != null) files = files.Prepend(primary);
        return new ApplicationRoutingRule
        {
            Directories = [NormalizePath(root)],
            Executables = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        };
    }
}
