using System.Security;
using System.Text.RegularExpressions;
using NPP.Models;
using NPP.Routing;
using static NPP.Models.ApplicationSelection;

namespace NPP.ViewModels;

public partial class MainViewModel
{
    private long _nextInstallationCheck;

    private static bool TracksInstallRoot(ApplicationListItem row) =>
        row.Kind == ApplicationTargetKind.InstalledApplication &&
        row.RuleGroup?.RoutingRule?.Directories.Contains(NormalizePath(row.InstallPath),
            StringComparer.OrdinalIgnoreCase) == true;

    private async Task CheckForMissingInstallationAsync()
    {
        if (!IsRoutingRunning || !CanRefreshApps || Environment.TickCount64 < _nextInstallationCheck) return;
        _nextInstallationCheck = Environment.TickCount64 + 5000;
        var roots = _applicationRows.Values.Where(TracksInstallRoot).Select(row => row.InstallPath).ToArray();
        // Ignore version subtree churn. Only loss of a selected install root warrants rediscovery.
        if (roots.Length == 0 || !await Task.Run(() => roots.Any(root => IsDefinitelyMissing(root, directory: true))))
            return;
        if (!IsRoutingRunning || !CanRefreshApps) return;
        _nextInstallationCheck = Environment.TickCount64 + 30000;
        await RefreshAppsAsync();
    }

    private static ApplicationRuleChanges ReconcileApplicationRules(
        IReadOnlyList<InstalledApp> apps, HomeInitializationSnapshot snapshot,
        CancellationToken token = default)
    {
        var removed = FindMissingManualTargets(snapshot, token);
        var relocations = FindRelocatedApplications(apps, snapshot, token);
        var movedSourceKeys = relocations.Select(relocation => CreateAppSourceKey(relocation.OldPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sourceKey, rule) in snapshot.Rules)
        {
            token.ThrowIfCancellationRequested();
            if (!sourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase) ||
                movedSourceKeys.Contains(sourceKey))
                continue;
            if (rule.Directories.Count > 0)
            {
                if (ScopeIsMissing(rule)) removed.Add(sourceKey);
                continue;
            }

            var remaining = new List<string>(rule.Executables.Count);
            foreach (var path in rule.Executables)
            {
                token.ThrowIfCancellationRequested();
                if (!IsDefinitelyMissing(path))
                    remaining.Add(path);
            }
            if (remaining.Count == 0)
                removed.Add(sourceKey);
            else if (remaining.Count < rule.Executables.Count)
                retained.Add(sourceKey, remaining);
        }

        // Older records can represent a checked installation with only its directory.
        foreach (var path in snapshot.SavedPaths)
        {
            token.ThrowIfCancellationRequested();
            var sourceKey = CreateAppSourceKey(path);
            if (!movedSourceKeys.Contains(sourceKey) && !snapshot.Rules.ContainsKey(sourceKey) &&
                IsDefinitelyMissing(path, directory: true))
                removed.Add(sourceKey);
        }

        return new ApplicationRuleChanges(relocations, removed, retained);
    }

    private static HashSet<string> FindMissingManualTargets(HomeInitializationSnapshot snapshot, CancellationToken token)
    {
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceKey, fixedExecutables) in snapshot.ManualTargets)
        {
            token.ThrowIfCancellationRequested();
            var (kind, path) = GetTargetLocation(sourceKey);
            if (snapshot.Rules.TryGetValue(sourceKey, out var rule) && !ScopeIsMissing(rule)) continue;
            if (!IsDefinitelyMissing(path, directory: kind == ApplicationTargetKind.Directory))
                continue;

            // Older hand-picked folder rules can include an EXE outside the folder.
            // Keep those usable paths even if the original folder has gone away.
            if (kind == ApplicationTargetKind.Directory && fixedExecutables?.Any(exe => !IsDefinitelyMissing(exe)) == true)
                continue;

            removed.Add(sourceKey);
        }
        return removed;
    }

    private static bool ScopeIsMissing(ApplicationRoutingRule rule) =>
        rule.Directories.All(directory => IsDefinitelyMissing(directory, directory: true)) &&
        rule.Executables.All(file => IsDefinitelyMissing(file));

    private static bool IsDefinitelyMissing(string path, bool directory = false)
    {
        if (!Path.IsPathFullyQualified(path))
            return true;

        try
        {
            return File.GetAttributes(path).HasFlag(FileAttributes.Directory) != directory;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or
                                               ArgumentException or NotSupportedException)
        {
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Access and sharing failures do not establish that a file is gone.
            return false;
        }
    }

    private void ApplyApplicationRuleChanges(ApplicationRuleChanges changes)
    {
        ApplyRelocatedApplications(changes.Relocations);
        if (changes.RemovedSourceKeys.Count == 0 && changes.RetainedPaths.Count == 0)
            return;

        var routing = _appState.Settings.Routing;
        foreach (var sourceKey in changes.RemovedSourceKeys)
        {
            routing.ApplicationRules.Remove(sourceKey);
            routing.ManualApplicationTargets.Remove(sourceKey);
            routing.ApplicationLaunch.Remove(sourceKey);
        }
        foreach (var (sourceKey, paths) in changes.RetainedPaths)
            routing.ApplicationRules[sourceKey] = new ApplicationRoutingRule { Executables = paths };

        _explicitlyRemovedSourceKeys.UnionWith(changes.RemovedSourceKeys);
        foreach (var app in _allApps.Where(app => changes.RemovedSourceKeys.Contains(CreateAppSourceKey(app.InstallPath))))
            app.IsSelected = false;

        foreach (var group in ProcessGroups.ToArray())
        {
            if (changes.RemovedSourceKeys.Contains(group.SourceKey))
                ProcessGroups.Remove(group);
            else if (changes.RetainedPaths.TryGetValue(group.SourceKey, out var paths))
            {
                var remaining = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                group.Processes.ReplaceAll(group.Processes
                    .Where(process => remaining.Contains(process.FullPath)).ToList());
            }
        }
    }

    private static List<RelocatedApplication> FindRelocatedApplications(
        IReadOnlyList<InstalledApp> apps,
        HomeInitializationSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        var discoveredPaths = apps.Select(app => NormalizePath(app.InstallPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = new List<(string OldPath, InstalledApp App)>();
        foreach (var oldPath in snapshot.SavedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (discoveredPaths.Contains(oldPath))
                continue;

            var oldExecutables = snapshot.Rules.GetValueOrDefault(CreateAppSourceKey(oldPath))?.Executables;
            var app = snapshot.ApplicationIdentities.TryGetValue(oldPath, out var identities)
                ? FindApplicationByIdentity(apps, identities)
                : FindLegacyVersionedApplication(apps, oldPath, oldExecutables);
            if (app != null && !snapshot.SavedPaths.Contains(NormalizePath(app.InstallPath)))
                matches.Add((oldPath, app));
        }

        var result = new List<RelocatedApplication>();
        foreach (var match in matches.GroupBy(pair => NormalizePath(pair.App.InstallPath), StringComparer.OrdinalIgnoreCase))
        {
            if (match.Count() != 1)
                continue;

            var (oldPath, app) = match.Single();
            var scope = snapshot.Rules.GetValueOrDefault(CreateAppSourceKey(oldPath));
            var oldExecutables = scope?.Executables;
            var declaredExecutable = GetDeclaredExecutablePath(app);
            var savedName = snapshot.ApplicationExecutableNames.GetValueOrDefault(oldPath);
            var executableName = GetExpectedExecutableName(oldPath, oldExecutables, savedName, declaredExecutable);
            if (executableName == null)
                continue;

            var group = new ProcessGroup { SourceKey = CreateAppSourceKey(app.InstallPath), GroupName = app.Name };
            if (scope is { Directories.Count: > 0 })
            {
                if (scope.Directories.Contains(oldPath, StringComparer.OrdinalIgnoreCase) && !app.HasDedicatedDirectory)
                    continue;
                var updated = RelocateScope(scope, oldPath, app.InstallPath, executableName,
                    declaredExecutable, cancellationToken);
                if (updated == null) continue;
                group.RoutingRule = updated;
                result.Add(new RelocatedApplication(oldPath, app, group, executableName));
                continue;
            }
            RestoreRelocatedExecutables(group, oldPath, app.InstallPath, oldExecutables,
                executableName, declaredExecutable, cancellationToken);
            if (group.Processes.Count > 0)
                result.Add(new RelocatedApplication(oldPath, app, group, executableName));
        }
        return result;
    }

    private static ApplicationRoutingRule? RelocateScope(ApplicationRoutingRule scope, string oldRoot, string newRoot,
        string primaryName, string? declared, CancellationToken token)
    {
        if (declared != null && !File.Exists(declared)) return null;
        var byName = new Lazy<ILookup<string, string>>(() => EnumerateExesSafe(newRoot, true, token)
            .ToLookup(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase));
        if (declared == null && byName.Value[primaryName].Take(2).Count() != 1) return null;

        string MovePath(string path)
        {
            if (path.Equals(oldRoot, StringComparison.OrdinalIgnoreCase)) return NormalizePath(newRoot);
            return IsWithinInstallPath(oldRoot, path)
                ? Path.Combine(newRoot, Path.GetRelativePath(oldRoot, path)) : path;
        }

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in scope.Executables)
        {
            var candidate = MovePath(path);
            if (IsWithinInstallPath(oldRoot, path) && IsDefinitelyMissing(candidate))
            {
                var matches = byName.Value[Path.GetFileName(path)].Take(2).ToArray();
                if (matches.Length != 1) continue;
                candidate = matches[0];
            }
            files.Add(candidate);
        }
        var directories = scope.Directories.Select(MovePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (directories.Count == 0 && files.Count == 0) return null;
        return new ApplicationRoutingRule { Directories = directories, Executables = [.. files] };
    }

    private static InstalledApp? FindLegacyVersionedApplication(
        IReadOnlyList<InstalledApp> apps, string oldPath, IReadOnlyList<string>? executables)
    {
        if (executables == null || !Path.IsPathFullyQualified(oldPath))
            return null;

        // Old profiles have no application identity. Only recover a versioned sibling
        // when its registered EXE also matches a known EXE inside the old directory.
        var oldLeaf = Path.GetFileName(oldPath);
        var oldParent = Path.GetDirectoryName(oldPath);
        var versionPattern = @"[0-9]+(?:\.[0-9]+)+";
        var pattern = Regex.Replace(oldLeaf, versionPattern, "#");
        if (pattern == oldLeaf)
            return null;

        var executableNames = executables.Where(path => IsWithinInstallPath(oldPath, path))
            .Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidates = apps.Where(app => GetDeclaredExecutablePath(app) is { } exe &&
            executableNames.Contains(Path.GetFileName(exe)) &&
            string.Equals(oldParent, Path.GetDirectoryName(NormalizePath(app.InstallPath)), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pattern, Regex.Replace(Path.GetFileName(NormalizePath(app.InstallPath)), versionPattern, "#"),
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static void RestoreRelocatedExecutables(ProcessGroup group, string oldRoot, string newRoot,
        IReadOnlyList<string>? oldPaths, string executableName, string? declaredExecutable, CancellationToken token)
    {
        var newPaths = EnumerateExesSafe(newRoot, recursive: true, token)
            .DistinctBy(NormalizePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(NormalizePath, StringComparer.OrdinalIgnoreCase);
        var byName = newPaths.Values.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        if (declaredExecutable != null)
        {
            if (!newPaths.ContainsKey(NormalizePath(declaredExecutable)))
                return;
        }
        else if (byName[executableName].Take(2).Count() != 1)
        {
            return;
        }

        if (oldPaths == null)
        {
            RestorePathsInto(newPaths.Values, group);
            return;
        }

        var mapped = new List<string>();
        var recoveredFromInstall = false;
        foreach (var path in oldPaths)
        {
            token.ThrowIfCancellationRequested();
            if (!IsWithinInstallPath(oldRoot, path))
            {
                if (File.Exists(path))
                    mapped.Add(path);
                continue;
            }

            var relative = Path.GetRelativePath(oldRoot, path);
            if (newPaths.TryGetValue(NormalizePath(Path.Combine(newRoot, relative)), out var relocated))
            {
                mapped.Add(relocated);
                recoveredFromInstall = true;
                continue;
            }

            // 安装树内部的布局也可能改变。只有新安装目录内唯一同名的文件可以替代原来的相对路径。
            var sameName = byName[Path.GetFileName(path)].Take(2).ToArray();
            if (sameName.Length == 1)
            {
                mapped.Add(sameName[0]);
                recoveredFromInstall = true;
            }
        }
        if (recoveredFromInstall)
            RestorePathsInto(mapped, group);
    }

    private void ApplyRelocatedApplications(IEnumerable<RelocatedApplication> relocations)
    {
        var routing = _appState.Settings.Routing;
        foreach (var relocation in relocations)
        {
            var oldKey = CreateAppSourceKey(relocation.OldPath);
            var oldGroup = ProcessGroups.FirstOrDefault(group =>
                group.SourceKey.Equals(oldKey, StringComparison.OrdinalIgnoreCase));

            _explicitlyRemovedSourceKeys.Add(oldKey);
            routing.ApplicationRules.Remove(oldKey);
            _explicitlyRemovedSourceKeys.Remove(relocation.Group.SourceKey);
            var newPath = NormalizePath(relocation.App.InstallPath);
            if (routing.SelectedApplicationIdentities.TryGetValue(relocation.OldPath, out var oldIdentities))
                routing.SelectedApplicationIdentities[newPath] = [.. oldIdentities];
            routing.SelectedApplicationExecutableNames[newPath] = relocation.ExecutableName;
            if (routing.ApplicationLaunch.Remove(oldKey, out var launch))
            {
                var oldExecutable = launch.ExecutablePath;
                if (oldExecutable is not null && IsWithinInstallPath(relocation.OldPath, oldExecutable))
                {
                    var relative = Path.GetRelativePath(relocation.OldPath, oldExecutable);
                    var candidate = Path.Combine(newPath, relative);
                    oldExecutable = File.Exists(candidate) && IsRoutedExecutable(relocation.Group, candidate)
                        ? candidate : null;
                }
                routing.ApplicationLaunch.TryAdd(relocation.Group.SourceKey, launch with { ExecutablePath = oldExecutable });
            }
            relocation.App.IsSelected = true;
            if (oldGroup == null) ProcessGroups.Add(relocation.Group);
            else ProcessGroups[ProcessGroups.IndexOf(oldGroup)] = relocation.Group;
        }
    }

    private sealed record RelocatedApplication(string OldPath, InstalledApp App, ProcessGroup Group, string ExecutableName);

    private sealed record ApplicationRuleChanges(
        List<RelocatedApplication> Relocations,
        HashSet<string> RemovedSourceKeys,
        Dictionary<string, List<string>> RetainedPaths)
    {
        public bool HasChanges => Relocations.Count > 0 || RemovedSourceKeys.Count > 0 || RetainedPaths.Count > 0;
    }
}
