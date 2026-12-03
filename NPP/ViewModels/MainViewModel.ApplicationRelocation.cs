using System.Text.RegularExpressions;
using NPP.Models;

namespace NPP.ViewModels;

public partial class MainViewModel
{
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
            var group = new ProcessGroup { SourceKey = CreateAppSourceKey(app.InstallPath), GroupName = app.Name };
            var oldExecutables = snapshot.SavedGroups.GetValueOrDefault(CreateAppSourceKey(oldPath));
            RestoreRelocatedExecutables(group, oldPath, app.InstallPath, oldExecutables, cancellationToken);
            if (group.Processes.Count > 0)
                result.Add(new RelocatedApplication(oldPath, app, group));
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
        var candidates = apps.Where(app => app.ExePath is { } exe &&
            executableNames.Contains(Path.GetFileName(exe)) &&
            string.Equals(oldParent, Path.GetDirectoryName(NormalizePath(app.InstallPath)), StringComparison.OrdinalIgnoreCase) &&
            string.Equals(pattern, Regex.Replace(Path.GetFileName(NormalizePath(app.InstallPath)), versionPattern, "#"),
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static void RestoreRelocatedExecutables(
        ProcessGroup group, string oldRoot, string newRoot, IReadOnlyList<string>? oldPaths, CancellationToken token)
    {
        var newPaths = EnumerateExesSafe(newRoot, recursive: true, token)
            .DistinctBy(NormalizePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(NormalizePath, StringComparer.OrdinalIgnoreCase);
        if (oldPaths == null)
        {
            RestorePathsInto(newPaths.Values, group);
            return;
        }

        var byName = newPaths.Values.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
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
        var identities = _appState.Settings.Routing.SelectedApplicationIdentities;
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
            if (identities.TryGetValue(relocation.OldPath, out var oldIdentities))
                identities[newPath] = [.. oldIdentities];
            relocation.App.IsSelected = true;
            ProcessGroups.Add(relocation.Group);
        }
    }

    private sealed record RelocatedApplication(string OldPath, InstalledApp App, ProcessGroup Group);
}
