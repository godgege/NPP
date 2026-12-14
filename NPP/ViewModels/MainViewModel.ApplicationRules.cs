using Microsoft.Windows.Storage.Pickers;
using NPP.Models;
using NPP.Routing;
using Serilog;
using static NPP.Models.ApplicationSelection;

namespace NPP.ViewModels;

public partial class MainViewModel
{
    private static ApplicationRoutingRule? SelectedScope(ApplicationListItem row)
    {
        if (row.Kind == ApplicationTargetKind.Executable && row.IncludeDirectory)
            return DirectoryRule(row.RoutingDirectory, [], row.InstallPath);
        if ((row.Kind == ApplicationTargetKind.Directory && row.FixedExecutables == null) ||
            row.InstalledApp is { HasDedicatedDirectory: true })
            return DirectoryRule(row.InstallPath, []);
        return null;
    }

    private static void SetGroupScope(ProcessGroup group, ApplicationRoutingRule rule, CancellationToken token = default)
    {
        var paths = rule.Directories.SelectMany(directory => EnumerateExesSafe(directory, true, token))
            .Concat(rule.Executables.Where(File.Exists));
        group.Processes.ReplaceAll(CreateProcessEntries(paths));
        group.RoutingRule = rule;
    }

    public async Task PickGroupDirectoryAsync(ApplicationListItem row)
    {
        if (!row.CanAddExecutable || !IsCurrentApplicationRow(row)) return;
        var picker = new FolderPicker(App.MainWindow.AppWindow.Id) { CommitButtonText = "添加分流目录" };
        if (await picker.PickSingleFolderAsync() is { } folder)
            await ChangeGroupPathAsync(row, folder.Path, directory: true, remove: false);
    }

    public Task ChangeGroupPathAsync(ApplicationListItem row, string path, bool directory, bool remove)
    {
        if (!row.CanAddExecutable || !IsCurrentApplicationRow(row) || row.RuleGroup is not { } group ||
            !Path.IsPathFullyQualified(path) || (!directory && !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))
            return Task.CompletedTask;
        path = NormalizePath(path);
        var scope = group.RoutingRule ?? new ApplicationRoutingRule { Executables = group.ExactPaths.ToList() };
        var paths = directory ? scope.Directories : scope.Executables;
        if (remove)
        {
            if (!row.RulePaths.Any(item => item.CanRemove && item.IsDirectory == directory &&
                item.Path.Equals(path, StringComparison.OrdinalIgnoreCase))) return Task.CompletedTask;
        }
        else if (paths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            row.SelectionMessage = "该路径已在分流范围中";
            return Task.CompletedTask;
        }

        var updated = remove
            ? paths.Where(value => !value.Equals(path, StringComparison.OrdinalIgnoreCase)).ToList()
            : [.. paths, path];
        var next = directory ? scope with { Directories = updated } : scope with { Executables = updated };
        return TrackBackgroundOperationAsync(UpdateGroupScopeAsync(row, group, next, remove ? null : path, directory));
    }

    private async Task UpdateGroupScopeAsync(ApplicationListItem row, ProcessGroup group, ApplicationRoutingRule next,
        string? added, bool directory)
    {
        var live = IsRoutingRunning;
        var cancellation = BeginApplicationSelectionUpdate();
        try
        {
            var replacement = new ProcessGroup { GroupName = group.GroupName, SourceKey = group.SourceKey };
            await Task.Run(() =>
            {
                if (added != null && (directory
                    ? !TryGetSafeDirectoryAttributes(added, out var attrs) || attrs.HasFlag(FileAttributes.ReparsePoint)
                    : !File.Exists(added)))
                    throw new IOException("无法访问所选路径");
                SetGroupScope(replacement, next, cancellation.Token);
            }, cancellation.Token);
            if (!IsCurrentApplicationScan(cancellation) || !IsCurrentApplicationRow(row) ||
                row.RuleGroup != group || !CanCommitApplicationSelection || live != IsRoutingRunning) return;
            if (live)
                await _routingManager.ReplaceApplicationRulesAsync(
                    ProcessGroups.Select(item => item == group ? replacement : item), cancellation.Token);

            ProcessGroups[ProcessGroups.IndexOf(group)] = replacement;
            row.SelectionMessage = string.Empty;
            RefreshApplicationRows();
            await SaveSelectionAsync();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            row.SelectionMessage = $"更新分流规则失败：{error.GetBaseException().Message}";
            Log.Error(error, "Failed to update application scope for {Group}", group.SourceKey);
        }
        finally { await FinishApplicationSelectionUpdateAsync(cancellation, live); }
    }

    private static async Task RefreshScopePreviewAsync(ApplicationListItem row, ProcessGroup group, CancellationToken token)
    {
        if (group.RoutingRule is not { } rule) return;
        var version = row.BeginPreview();
        try
        {
            var preview = new ProcessGroup();
            await Task.Run(() => SetGroupScope(preview, rule, token), token);
            if (row.RuleGroup == group && group.RoutingRule == rule)
                group.Processes.ReplaceAll(preview.Processes);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { row.CompletePreview(version, null, string.Empty); }
    }
}
