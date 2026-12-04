using System.Security;
using System.Text.RegularExpressions;
using NPP.Models;

namespace NPP.ViewModels;

public partial class MainViewModel
{
    private static ApplicationRuleChanges ReconcileApplicationRules(
        IReadOnlyList<InstalledApp> apps, HomeInitializationSnapshot snapshot, bool includeInstalledApps = true,
        CancellationToken token = default)
    {
        var removed = FindMissingManualTargets(snapshot, token);
        if (!includeInstalledApps)
            return new ApplicationRuleChanges([], removed, new(StringComparer.OrdinalIgnoreCase));

        var relocations = FindRelocatedApplications(apps, snapshot, token);
        var movedSourceKeys = relocations.Select(relocation => CreateAppSourceKey(relocation.OldPath))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var retained = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

        foreach (var (sourceKey, paths) in snapshot.SavedGroups)
        {
            token.ThrowIfCancellationRequested();
            if (!sourceKey.StartsWith(AppSourcePrefix, StringComparison.OrdinalIgnoreCase) ||
                movedSourceKeys.Contains(sourceKey))
                continue;

            var remaining = new List<string>(paths.Count);
            foreach (var path in paths)
            {
                token.ThrowIfCancellationRequested();
                if (!IsDefinitelyMissing(path))
                    remaining.Add(path);
            }
            if (remaining.Count == 0)
                removed.Add(sourceKey);
            else if (remaining.Count < paths.Count)
                retained.Add(sourceKey, remaining);
        }

        // Older records can represent a checked installation with only its directory.
        foreach (var path in snapshot.SavedPaths)
        {
            token.ThrowIfCancellationRequested();
            var sourceKey = CreateAppSourceKey(path);
            if (!movedSourceKeys.Contains(sourceKey) && !snapshot.SavedGroups.ContainsKey(sourceKey) &&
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
            if (!IsDefinitelyMissing(path, directory: kind == ApplicationTargetKind.Directory))
                continue;

            // Older hand-picked folder rules can include an EXE outside the folder.
            // Keep those usable paths even if the original folder has gone away.
            if (kind == ApplicationTargetKind.Directory &&
                (fixedExecutables?.Any(exe => !IsDefinitelyMissing(exe)) == true ||
                 snapshot.SavedGroups.GetValueOrDefault(sourceKey)?.Any(exe => !IsDefinitelyMissing(exe)) == true))
                continue;

            removed.Add(sourceKey);
        }
        return removed;
    }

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
        var savedGroups = CopySavedGroups(routing.ProcessGroups);
        foreach (var sourceKey in changes.RemovedSourceKeys)
        {
            savedGroups.Remove(sourceKey);
            routing.ManualApplicationTargets.Remove(sourceKey);
            routing.ApplicationLaunch.Remove(sourceKey);
        }
        foreach (var (sourceKey, paths) in changes.RetainedPaths)
            savedGroups[sourceKey] = paths;
        routing.ProcessGroups = savedGroups;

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

            var oldExecutables = snapshot.SavedGroups.GetValueOrDefault(CreateAppSourceKey(oldPath));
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
            var oldExecutables = snapshot.SavedGroups.GetValueOrDefault(CreateAppSourceKey(oldPath));
            var declaredExecutable = GetDeclaredExecutablePath(app);
            var executableName = GetExpectedExecutableName(oldPath, oldExecutables,
                snapshot.ApplicationExecutableNames.GetValueOrDefault(oldPath), declaredExecutable);
            if (executableName == null)
                continue;

            var group = new ProcessGroup { SourceKey = CreateAppSourceKey(app.InstallPath), GroupName = app.Name };
            RestoreRelocatedExecutables(group, oldPath, app.InstallPath, oldExecutables,
                executableName, declaredExecutable, cancellationToken);
            if (group.Processes.Count > 0)
                result.Add(new RelocatedApplication(oldPath, app, group, executableName));
        }
        return result;
    }

    private static InstalledApp? FindApplicationByIdentity(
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

    private static string? GetDeclaredExecutablePath(InstalledApp app) =>
        app.ExePath is { } path &&
        Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase) &&
        IsWithinInstallPath(NormalizePath(app.InstallPath), path) ? path : null;

    private static string? GetExpectedExecutableName(string oldRoot, IReadOnlyList<string>? oldPaths,
        string? savedName, string? declaredExecutable)
    {
        var currentName = Path.GetFileName(declaredExecutable);
        if (savedName != null)
            return currentName == null || savedName.Equals(currentName, StringComparison.OrdinalIgnoreCase)
                ? savedName : null;

        // Earlier profiles stored the selected paths, but not the app's registered EXE.
        return currentName != null && oldPaths?.Any(path =>
            IsWithinInstallPath(oldRoot, path) &&
            currentName.Equals(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase)) == true
            ? currentName : null;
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

    private static bool IsWithinInstallPath(string root, string path)
    {
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return Path.IsPathFullyQualified(path) &&
               NormalizePath(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private void ApplyRelocatedApplications(IEnumerable<RelocatedApplication> relocations)
    {
        var routing = _appState.Settings.Routing;
        foreach (var relocation in relocations)
        {
            var oldKey = CreateAppSourceKey(relocation.OldPath);
            var oldGroup = ProcessGroups.FirstOrDefault(group =>
                group.SourceKey.Equals(oldKey, StringComparison.OrdinalIgnoreCase));
            if (oldGroup != null)
                ProcessGroups.Remove(oldGroup);

            _explicitlyRemovedSourceKeys.Add(oldKey);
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
                    oldExecutable = relocation.Group.Processes.Any(process =>
                        process.FullPath.Equals(candidate, StringComparison.OrdinalIgnoreCase)) ? candidate : null;
                }
                routing.ApplicationLaunch.TryAdd(relocation.Group.SourceKey, launch with { ExecutablePath = oldExecutable });
            }
            relocation.App.IsSelected = true;
            ProcessGroups.Add(relocation.Group);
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
