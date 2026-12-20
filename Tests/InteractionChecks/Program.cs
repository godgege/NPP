using System.Collections.Specialized;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using NPP.Configuration;
using NPP.Models;
using NPP.Routing;
using NPP.Services;
using NPP.ViewModels;
using NPP.Nodes;
using NPP.Nodes.V2rayN;

namespace NPP.InteractionChecks;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var controller = DispatcherQueueController.CreateOnCurrentThread();
        SynchronizationContext.SetSynchronizationContext(
            new DispatcherQueueSynchronizationContext(controller.DispatcherQueue));
        controller.DispatcherQueue.TryEnqueue(async () =>
        {
            await InteractionChecks.RunAsync();
            controller.DispatcherQueue.EnqueueEventLoopExit();
        });
        controller.DispatcherQueue.RunEventLoop();
    }
}

internal static class InteractionChecks
{
    private static async Task LoadPathProfileAsync(SettingsStore store, AppSettings settings,
        Dictionary<string, string[]> groups)
    {
        var document = JsonSerializer.SerializeToNode(settings, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var routing = document["routing"]!.AsObject();
        routing.Remove("applicationRules");
        routing["processGroups"] = JsonSerializer.SerializeToNode(groups);
        if (settings.DataVersion == 0) document.AsObject().Remove("dataVersion");
        Directory.CreateDirectory(Path.GetDirectoryName(store.FileFullName)!);
        await File.WriteAllTextAsync(store.FileFullName, document.ToJsonString());
        await store.LoadAsync();
    }

    private static Task WaitForApplicationSearchAsync()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.GetForCurrentThread().TryEnqueue(DispatcherQueuePriority.Low, () => completed.SetResult()))
            throw new InvalidOperationException("Could not queue the application search check.");

        return completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public static async Task RunAsync()
    {
        var results = Path.GetFullPath(Path.Combine("Tests", "results"));
        Directory.CreateDirectory(results);
        var log = new List<string>();
        var passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
            log.Add("PASS: " + message);
            passed++;
        }
        try
        {
            NativeClientWindowChecks.Run(Check);
            var root = Path.Combine(results, "Interaction-" + Guid.NewGuid().ToString("N"));
            var originalDirectory = Path.Combine(root, "Original");
            var newDirectory = Path.Combine(root, "New");
            var manualDirectory = Path.Combine(root, "Zulu Folder");
            var nestedDirectory = Path.Combine(manualDirectory, "nested");
            var fileDirectory = Path.Combine(root, "Files");
            var emptyDirectory = Path.Combine(root, "Empty Folder");
            Directory.CreateDirectory(originalDirectory);
            Directory.CreateDirectory(newDirectory);
            Directory.CreateDirectory(nestedDirectory);
            Directory.CreateDirectory(fileDirectory);
            Directory.CreateDirectory(emptyDirectory);
            var originalExe = Path.Combine(originalDirectory, "original.exe");
            var extraExe = Path.Combine(originalDirectory, "extra.exe");
            var newExe = Path.Combine(newDirectory, "new.exe");
            var folderExe = Path.Combine(manualDirectory, "folder.exe");
            var nestedExe = Path.Combine(nestedDirectory, "nested.exe");
            var manualExe = Path.Combine(fileDirectory, "A Exact File.exe");
            var siblingExe = Path.Combine(fileDirectory, "sibling.exe");
            foreach (var executable in new[] { originalExe, extraExe, newExe, folderExe, nestedExe, manualExe, siblingExe })
                await File.WriteAllTextAsync(executable, "test executable");
            var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), root);
            var store = new SettingsStore(state);
            var backend = new FakeBackend();
            var routing = new RoutingManager(new ProcessRouter(backend), state);
            var catalog = new FakeDiscovery
            {
                Discover = _ => Task.FromResult(new List<InstalledApp>
                {
                    new() { Name = "Original", InstallPath = originalDirectory }
                })
            };
            using var viewModel = new MainViewModel(state, routing, store, catalog);
            var clientPaths = new NodeClientPaths(Path.Combine(root, "node-app"), Path.Combine(root, "node-data"));
            var savedNodeConfig = Path.Combine(clientPaths.DataDirectory, "clients", "v2rayN", "guiConfigs", "settings.json");
            Directory.CreateDirectory(Path.GetDirectoryName(savedNodeConfig)!);
            await File.WriteAllTextAsync(savedNodeConfig, "saved node settings");
            var client = new EmbeddedV2rayNService(clientPaths, new V2rayNUpdateService(clientPaths),
                SynchronizationContext.Current!);
            await client.StopClientAsync();
            await client.StopClientAsync();
            Check(!client.ShutdownToken.IsCancellationRequested && !client.IsStopping && client.ProcessId is null,
                "manual client stops are repeatable and keep the service available for the next start");
            Check(await File.ReadAllTextAsync(savedNodeConfig) == "saved node settings",
                "stopping a client preserves its downloaded data and node configuration");
            await client.StopAsync();
            Check(client.ShutdownToken.IsCancellationRequested,
                "application shutdown still cancels outstanding client operations");
            await viewModel.InitializeAsync();
            var startFeedback = new List<string>();
            viewModel.RoutingStartFailed += (_, message) => startFeedback.Add(message);
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(backend.StartCount == 0 && routing.CurrentState == RoutingState.Stopped &&
                  startFeedback.Single().Contains("勾选至少一个应用", StringComparison.Ordinal),
                "starting without a selection requests actionable feedback without enabling the backend");
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(startFeedback.Count == 2,
                "repeated rejected starts still request feedback when the validation message is unchanged");
            var validPort = viewModel.ProxyPort;
            viewModel.ProxyPort = "0";
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(backend.StartCount == 0 && startFeedback.Count == 3 &&
                  startFeedback[^1].Contains("端口", StringComparison.Ordinal),
                "other startup validation failures also reach the visible feedback path");
            viewModel.ProxyPort = validPort;
            var original = viewModel.FilteredApps.Single();
            await viewModel.ShowApplicationDetailsAsync(original);
            Check(!original.IsExpanded && !original.IsSelected && original.RuleGroup is null && !original.Executables.Any(),
                "installed applications start collapsed and do not load executable previews while closed");
            await viewModel.SetApplicationSelectedAsync(original, true);
            original = viewModel.FilteredApps.Single();
            Check(original.IsSelected && !original.IsExpanded,
                "checking a collapsed app leaves the details closed");
            await viewModel.SetApplicationSelectedAsync(original, false);
            Check(!original.IsSelected && !original.IsExpanded && !original.Executables.Any(),
                "unchecking a collapsed app does not load an executable preview");

            original.IsExpanded = true;
            await viewModel.ShowApplicationDetailsAsync(original);
            Check(original.Executables.Select(process => process.FullPath).ToHashSet().SetEquals(new[] { originalExe, extraExe }),
                "opening an unchecked app previews the executables in its install directory");
            await viewModel.SetApplicationSelectedAsync(original, true);
            original = viewModel.FilteredApps.Single();
            Check(original.IsSelected && original.IsExpanded,
                "checking an expanded app keeps the details open");
            var group = viewModel.ProcessGroups.Single();
            // A manually edited group must survive rediscovery without rescanning.
            group.Processes.Remove(group.Processes.Single(process => process.FullPath == extraExe));
            await viewModel.SaveSettingsAsync();
            var savedGroup = state.Settings.Routing.ApplicationRules[group.SourceKey].Executables.ToArray();
            original.IsExpanded = false;
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(startFeedback.Count == 3, "a valid start does not repeat an earlier validation prompt");
            Check(routing.CurrentState == RoutingState.Running && !viewModel.CanEditConfiguration &&
                  viewModel.CanBrowseApplications && viewModel.CanRefreshApps,
                "running routing keeps browsing and refresh available while locking rule edits");
            Check(!original.IsEditable && !group.IsEditable && viewModel.AddExeToGroupCommand.CanExecute(group),
                "running apps can add individual rule paths without changing the entire selection");
            original.IsExpanded = true;
            await viewModel.ShowApplicationDetailsAsync(original);
            Check(original.IsExpanded && ReferenceEquals(group, original.RuleGroup) &&
                  original.Executables.Select(process => process.FullPath).SequenceEqual(new[] { originalExe }),
                "expanding a selected app while routing shows its exact edited rule membership");
            original.IsExpanded = false;
            viewModel.SearchText = "Original";

            var pending = new TaskCompletionSource<List<InstalledApp>>(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.Discover = token => pending.Task.WaitAsync(token);
            var refresh = viewModel.RefreshAppsCommand.ExecuteAsync(null);
            Check(viewModel.IsRefreshingApps && !viewModel.RefreshAppsCommand.CanExecute(null) && viewModel.CanStartStop,
                "refresh prevents duplicate scans without blocking the stop action");
            pending.SetResult([
                new() { Name = "Original updated", InstallPath = originalDirectory },
                new() { Name = "Original new app", InstallPath = newDirectory }
            ]);
            await refresh;
            Check(viewModel.SearchText == "Original" && viewModel.FilteredApps.Count == 2 &&
                  viewModel.FilteredApps.Single(app => app.InstallPath == originalDirectory).IsSelected &&
                  !viewModel.FilteredApps.Single(app => app.InstallPath == newDirectory).IsSelected,
                "refresh exposes newly installed apps while preserving search and selected applications");
            Check(ReferenceEquals(group, viewModel.ProcessGroups.Single()) && group.Processes.Count == 1 &&
                  group.Processes.Single().FullPath == originalExe &&
                  savedGroup.SequenceEqual(state.Settings.Routing.ApplicationRules[group.SourceKey].Executables) && backend.StartCount == 1,
                "refresh preserves edited process groups, persisted rules and the running backend session");
            Check(viewModel.FilteredApps.All(app => !app.IsEditable) &&
                  viewModel.FilteredApps.Single(app => app.InstallPath == newDirectory).CanToggleSelection,
                "refresh exposes live selection for a new app while leaving its rule details read-only");

            var discovered = viewModel.FilteredApps.Single(app => app.InstallPath == newDirectory);
            var unfiltered = viewModel.FilteredApps.ToArray();
            var searchChanges = new List<NotifyCollectionChangedAction>();
            void RecordSearchChange(object? sender, NotifyCollectionChangedEventArgs args) => searchChanges.Add(args.Action);
            viewModel.FilteredApps.CollectionChanged += RecordSearchChange;
            viewModel.SearchText = "no matching application";
            viewModel.SearchText = "  nEw  ";
            Check(viewModel.FilteredApps.SequenceEqual(unfiltered), "text input leaves the collection alone until the input callback returns");
            await WaitForApplicationSearchAsync();
            Check(viewModel.FilteredApps.Count == 1 && viewModel.FilteredApps[0] == discovered &&
                  searchChanges.Count == 1 && searchChanges[0] == NotifyCollectionChangedAction.Remove,
                "rapid input applies only the latest query to the existing application rows");

            viewModel.SearchText = string.Empty;
            await WaitForApplicationSearchAsync();
            viewModel.FilteredApps.CollectionChanged -= RecordSearchChange;
            Check(viewModel.FilteredApps.SequenceEqual(unfiltered) && viewModel.FilteredApps[0].IsSelected &&
                  searchChanges.SequenceEqual(new[] { NotifyCollectionChangedAction.Remove, NotifyCollectionChangedAction.Add }) &&
                  backend.IsActive && backend.StartCount == 1 && backend.AddedPaths.Count == 0 && backend.RemovedPaths.Count == 0,
                "clearing search restores the same rows with selected apps first and leaves the running rules intact");
            viewModel.SearchText = "Original";

            Check(!discovered.IsExpanded && !discovered.Executables.Any(),
                "refresh leaves a newly discovered app collapsed with no executable preview");
            discovered.IsExpanded = true;
            await viewModel.ShowApplicationDetailsAsync(discovered);
            Check(discovered.IsExpanded && !discovered.IsSelected && discovered.RuleGroup is null &&
                  discovered.Executables.Select(process => process.FullPath).SequenceEqual(new[] { newExe }),
                "an unchecked app can load its executable preview while routing");
            discovered.IsExpanded = false;
            Check(viewModel.ProcessGroups.Single() == group && state.Settings.Routing.ApplicationRules.Count == 1 &&
                  savedGroup.SequenceEqual(state.Settings.Routing.ApplicationRules[group.SourceKey].Executables) && backend.StartCount == 1,
                "viewing or collapsing an app preserves saved rules and the running backend session");

            var retained = viewModel.FilteredApps.ToArray();
            catalog.Discover = _ => Task.FromException<List<InstalledApp>>(new IOException("simulated discovery failure"));
            await viewModel.RefreshAppsCommand.ExecuteAsync(null);
            Check(retained.SequenceEqual(viewModel.FilteredApps) && viewModel.CanRefreshApps && !viewModel.IsRefreshingApps,
                "failed refresh preserves the previous list and allows retry");
            viewModel.ClearSelection();
            await viewModel.AddExeToGroupCommand.ExecuteAsync(new ProcessGroup { SourceKey = group.SourceKey });
            var checkedApp = viewModel.FilteredApps.Single(app => app.InstallPath == originalDirectory);
            backend.BeforeRemove = _ => throw new IOException("simulated rule removal failure");
            await viewModel.SetApplicationSelectedAsync(checkedApp, false);
            backend.BeforeRemove = null;
            Check(viewModel.ProcessGroups.Single() == group && checkedApp.IsSelected && !discovered.IsSelected &&
                  !discovered.IsExpanded && discovered.Executables.Select(process => process.FullPath).SequenceEqual(new[] { newExe }),
                "bulk clearing, stale edits and failed live removals preserve the active group");

            catalog.Discover = _ => Task.FromResult(new List<InstalledApp>());
            await viewModel.RefreshAppsCommand.ExecuteAsync(null);
            var retainedRule = viewModel.FilteredApps.Single();
            Check(retainedRule.IsSelected && ReferenceEquals(group, retainedRule.RuleGroup),
                "a saved rule stays visible when its app is absent from discovery");

            viewModel.SearchText = string.Empty;
            await viewModel.AddApplicationDirectoryAsync(manualDirectory);
            Check(viewModel.AddApplicationFileCommand.CanExecute(null) &&
                  viewModel.FilteredApps.Single() == retainedRule && state.Settings.Routing.ManualApplicationTargets.Count == 0,
                "running routing allows the executable picker and keeps directory additions locked");

            var options = viewModel.GetAdvancedProxySettings();
            await viewModel.SaveAdvancedProxySettingsAsync(options with { AutoStart = false });
            Check(!state.Settings.Routing.AutoStart && routing.CurrentState == RoutingState.Running,
                "the next-launch preference can be saved without changing the running session");
            var rejected = false;
            try { await viewModel.SaveAdvancedProxySettingsAsync(options with { EnableUdp = !options.EnableUdp }); }
            catch (InvalidOperationException) { rejected = true; }
            Check(rejected, "traffic settings remain locked until routing stops");
            var stopFeedback = new List<string>();
            viewModel.RoutingStopFailed += (_, message) => stopFeedback.Add(message);
            backend.FailStop = true;
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(routing.CurrentState == RoutingState.Running && !viewModel.CanEditConfiguration &&
                  stopFeedback.Single().Contains("停止失败", StringComparison.Ordinal),
                "a failed stop requests visible feedback and keeps configuration locked while the backend is active");
            backend.FailStop = false;
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(stopFeedback.Count == 1, "a successful stop retry does not repeat the earlier failure prompt");
            Check(viewModel.CanEditConfiguration && group.IsEditable &&
                  viewModel.FilteredApps.All(app => app.IsEditable),
                "stopping routing restores all rule editing controls");

            await viewModel.SetApplicationSelectedAsync(discovered, true);
            Check(!discovered.IsSelected && viewModel.ProcessGroups.Single() == group,
                "a stale discovery row cannot create a routing rule after it has been removed");

            await viewModel.AddApplicationDirectoryAsync(emptyDirectory);
            var emptyRow = viewModel.FilteredApps.Single(row => row.Kind == ApplicationTargetKind.Directory);
            await viewModel.AddApplicationDirectoryAsync(emptyDirectory);
            Check(viewModel.FilteredApps.Single(row => row.Kind == ApplicationTargetKind.Directory) == emptyRow,
                "adding the same folder twice keeps one row");
            await viewModel.SetApplicationSelectedAsync(emptyRow, true);
            Check(!emptyRow.IsSelected && !emptyRow.IsExpanded &&
                  emptyRow.SelectionMessage.Contains("未找到", StringComparison.Ordinal) &&
                  viewModel.ProcessGroups.Single() == group,
                "checking an empty folder shows inline feedback while leaving the row collapsed and unchecked");
            await viewModel.RemoveApplicationEntryAsync(emptyRow);
            Check(!viewModel.FilteredApps.Contains(emptyRow) &&
                  !state.Settings.Routing.ManualApplicationTargets.ContainsKey(emptyRow.SourceKey),
                "an empty folder can still be removed after selection fails");

            await viewModel.AddApplicationExecutableAsync(manualExe);
            await viewModel.AddApplicationDirectoryAsync(manualDirectory);
            var fileRow = viewModel.FilteredApps.Single(row => row.Kind == ApplicationTargetKind.Executable);
            var folderRow = viewModel.FilteredApps.Single(row => row.Kind == ApplicationTargetKind.Directory);
            Check(fileRow.IsManualEntry && folderRow.IsManualEntry && !fileRow.IsSelected && !folderRow.IsSelected &&
                  !fileRow.IsExpanded && !folderRow.IsExpanded &&
                  viewModel.FilteredApps.Select(row => row.SourceKey)
                      .SequenceEqual(new[] { group.SourceKey, fileRow.SourceKey, folderRow.SourceKey }) &&
                  viewModel.ProcessGroups.Single() == group,
                "direct additions put collapsed unchecked files and folders after the checked app");

            var reloadedState = new ApplicationState(root, state.ExecutablePath, root);
            var reloadedStore = new SettingsStore(reloadedState);
            await reloadedStore.LoadAsync();
            Check(reloadedState.Settings.Routing.ManualApplicationTargets.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                      .SetEquals(new[] { fileRow.SourceKey, folderRow.SourceKey }) &&
                  reloadedState.Settings.Routing.ManualApplicationTargets.Values.All(paths => paths is null),
                "new manual definitions are saved immediately, independently of selection");

            await viewModel.SetApplicationSelectedAsync(fileRow, true);
            await viewModel.SetApplicationSelectedAsync(folderRow, true);
            Check(fileRow.IsSelected && folderRow.IsSelected &&
                  fileRow.Executables.Select(process => process.FullPath).SequenceEqual(new[] { manualExe }) &&
                  folderRow.Executables.Select(process => process.FullPath).ToHashSet().SetEquals(new[] { folderExe, nestedExe }),
                "a file targets one executable and a folder includes nested executables");
            await viewModel.StartStopCommand.ExecuteAsync(null);
            Check(backend.LastRequest?.ExecutablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase)
                      .SetEquals(new[] { originalExe, manualExe }) == true &&
                  backend.LastRequest.DirectoryPaths.SequenceEqual(new[] { manualDirectory }),
                "routing receives one directory rule for a whole folder and the two exact files");
            Check(folderRow.CanRemove && !folderRow.IsEditable && folderRow.CanToggleSelection,
                "a running manual entry can be unchecked or removed");
            var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnTrafficSample(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                if (args.PropertyName == nameof(folderRow.InboundRate) && folderRow.InboundRate != "0 B/s")
                    sampled.TrySetResult();
            }
            folderRow.PropertyChanged += OnTrafficSample;
            backend.RuleDownloads = [new RuleDownload(ProcessPathRules.DirectoryKey(manualDirectory), 4096)];
            await sampled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            folderRow.PropertyChanged -= OnTrafficSample;
            backend.RuleDownloads = [];
            await viewModel.SetApplicationSelectedAsync(folderRow, false);
            Check(!folderRow.IsSelected && !backend.ActiveRules.ContainsKey(ProcessPathRules.DirectoryKey(manualDirectory)) &&
                  backend.ActiveRules.ContainsKey(manualExe), "unchecking a live folder withdraws only its directory rule");
            Check(folderRow.InboundRate == "0 B/s" && folderRow.InboundPoints is null,
                "unchecking an application clears its download rate and chart while routing continues");
            await viewModel.StartStopCommand.ExecuteAsync(null);

            viewModel.ClearSelection();
            await viewModel.WaitForActiveOperationAsync();
            await reloadedStore.LoadAsync();
            Check(viewModel.FilteredApps.Select(row => row.Kind)
                      .SequenceEqual(new[] { ApplicationTargetKind.Executable, ApplicationTargetKind.Directory }) &&
                  viewModel.FilteredApps.All(row => row.IsManualEntry && !row.IsSelected) &&
                  reloadedState.Settings.Routing.ApplicationRules.Count == 0 &&
                  reloadedState.Settings.Routing.ManualApplicationTargets.Count == 2,
                "clearing selection preserves unchecked manual entries and saves the cleared routing membership");

            fileRow = viewModel.FilteredApps.Single(row => row.Kind == ApplicationTargetKind.Executable);
            await viewModel.RemoveApplicationEntryAsync(fileRow);
            await reloadedStore.LoadAsync();
            Check(viewModel.FilteredApps.Single().Kind == ApplicationTargetKind.Directory &&
                  reloadedState.Settings.Routing.ManualApplicationTargets.Count == 1 &&
                  reloadedState.Settings.Routing.ManualApplicationTargets.ContainsKey(folderRow.SourceKey),
                "explicit removal deletes the chosen manual definition without removing other entries");

            viewModel.ProxyHost = "192.0.2.25";
            await viewModel.SaveSettingsAsync();
            await reloadedStore.LoadAsync();
            Check(viewModel.CanEditConfiguration && reloadedState.Settings.Routing.ProxyHost == "192.0.2.25",
                "the stopped proxy address is directly editable and survives saving and loading");
            await viewModel.SaveAdvancedProxySettingsAsync(viewModel.GetAdvancedProxySettings());
            Check(viewModel.ProxyHost == "192.0.2.25" && state.Settings.Routing.ProxyHost == "192.0.2.25",
                "saving routing options cannot silently reset a custom proxy address to localhost");

            var legacyState = new ApplicationState(root, state.ExecutablePath, Path.Combine(root, "legacy-manual"));
            var legacyStore = new SettingsStore(legacyState);
            var legacySource = $"directory|{originalDirectory}";
            await LoadPathProfileAsync(legacyStore, legacyState.Settings, new() { [legacySource] = [originalExe] });
            var legacyCatalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp>()) };
            using var legacyViewModel = new MainViewModel(legacyState, new RoutingManager(new ProcessRouter(new FakeBackend()), legacyState),
                legacyStore, legacyCatalog);
            await legacyViewModel.InitializeAsync();
            var legacyRow = legacyViewModel.FilteredApps.Single();
            Check(legacyRow.Kind == ApplicationTargetKind.Directory && legacyRow.IsManualEntry && legacyRow.IsSelected &&
                  legacyRow.Executables.Select(process => process.FullPath).SequenceEqual(new[] { originalExe }),
                "a legacy directory selection opens as one checked folder with its exact saved executable membership");
            legacyViewModel.ClearSelection();
            await legacyViewModel.WaitForActiveOperationAsync();
            var legacyReloaded = new ApplicationState(root, state.ExecutablePath, legacyState.DataDirectory);
            var legacyReloadedStore = new SettingsStore(legacyReloaded);
            await legacyReloadedStore.LoadAsync();
            Check(legacyReloaded.Settings.Routing.ApplicationRules.Count == 0 &&
                  legacyReloaded.Settings.Routing.ManualApplicationTargets[legacyRow.SourceKey]?.SequenceEqual(new[] { originalExe }) == true,
                "clearing a legacy folder saves its exact path set without any active process rules");
            using var reopenedLegacy = new MainViewModel(legacyReloaded,
                new RoutingManager(new ProcessRouter(new FakeBackend()), legacyReloaded), legacyReloadedStore, legacyCatalog);
            await reopenedLegacy.InitializeAsync();
            var reopenedLegacyRow = reopenedLegacy.FilteredApps.Single();
            Check(reopenedLegacyRow.IsManualEntry && !reopenedLegacyRow.IsSelected,
                "reopening after clear retains the unchecked legacy folder");
            await reopenedLegacy.SetApplicationSelectedAsync(reopenedLegacyRow, true);
            Check(reopenedLegacyRow.IsSelected &&
                  reopenedLegacyRow.Executables.Select(process => process.FullPath).SequenceEqual(new[] { originalExe }),
                "rechecking a legacy folder does not include other executables from the same directory");

            await CheckApplicationRelocationAsync(root, Check);
            await CheckCodexRelocationAsync(root, Check);
            await CheckDirectoryRulesAsync(root, Check);
            await CheckManualRuleMigrationAsync(root, Check);
            await CheckLegacyApplicationRelocationAsync(root, Check);
            await CheckStaleApplicationRulesAsync(root, Check);
            await CheckMissingManualTargetsAsync(root, Check);
            await CheckApplicationListOrderingAsync(root, Check);
            await CheckManualApplicationDirectoryRoutingAsync(root, Check);
            await CheckApplicationLaunchStartsRoutingAsync(root, Check);
            await CheckLiveApplicationSelectionAsync(root, originalExe, newExe, Check);
            await CheckLiveApplicationRemovalAsync(root, originalExe, manualExe, siblingExe, Check);

            pending = new TaskCompletionSource<List<InstalledApp>>(TaskCreationOptions.RunContinuationsAsynchronously);
            catalog.Discover = token => pending.Task.WaitAsync(token);
            retained = viewModel.FilteredApps.ToArray();
            refresh = viewModel.RefreshAppsCommand.ExecuteAsync(null);
            viewModel.BeginShutdown();
            await refresh;
            await viewModel.WaitForActiveOperationAsync();
            Check(!viewModel.IsRefreshingApps && !viewModel.CanRefreshApps && retained.SequenceEqual(viewModel.FilteredApps),
                "shutdown cancels refresh without replacing the visible list");
            log.Add($"{passed} interaction checks passed.");
            Environment.ExitCode = 0;
        }
        catch (Exception exception)
        {
            log.Add(exception.ToString());
            Environment.ExitCode = 1;
        }
        finally
        {
            await File.WriteAllLinesAsync(Path.Combine(results, "interaction-checks.log"), log);
        }
    }

    private static async Task CheckLiveApplicationSelectionAsync(string root, string originalExe, string newExe,
        Action<bool, string> check)
    {
        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(root, "live-selection"));
        var store = new SettingsStore(state);
        var backend = new FakeBackend();
        var routing = new RoutingManager(new ProcessRouter(backend), state);
        var original = new InstalledApp { Name = "Original", InstallPath = Path.GetDirectoryName(originalExe)! };
        var added = new InstalledApp { Name = "New", InstallPath = Path.GetDirectoryName(newExe)! };
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp> { original }) };
        using var viewModel = new MainViewModel(state, routing, store, catalog);
        await viewModel.InitializeAsync();
        await viewModel.SetApplicationSelectedAsync(viewModel.FilteredApps.Single(), true);
        await viewModel.StartStopCommand.ExecuteAsync(null);
        catalog.Discover = _ => Task.FromResult(new List<InstalledApp> { original, added });
        await viewModel.RefreshAppsCommand.ExecuteAsync(null);
        var row = viewModel.FilteredApps.Single(item => item.Name == added.Name);
        var previousSettings = await File.ReadAllTextAsync(store.FileFullName);

        backend.BeforeAdd = _ => throw new IOException("simulated rule update failure");
        await viewModel.SetApplicationSelectedAsync(row, true);
        check(!row.IsSelected && row.CanToggleSelection && backend.AddedPaths.Count == 0 && backend.IsActive &&
              viewModel.ProcessGroups.Count == 1 && await File.ReadAllTextAsync(store.FileFullName) == previousSettings &&
              viewModel.ApplicationSelectionStatusText.Contains("添加分流规则失败", StringComparison.Ordinal),
            "when a live addition fails, the app can be retried and saved and active rules are untouched");

        var updating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeAdd = token =>
        {
            updating.SetResult();
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var selection = viewModel.SetApplicationSelectedAsync(row, true);
        await updating.Task.WaitAsync(TimeSpan.FromSeconds(5));
        check(viewModel.CanStartStop && !row.IsSelected && !row.CanToggleSelection,
            "stopping remains available while a live selection is pending");
        await viewModel.StartStopCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(5));
        await selection.WaitAsync(TimeSpan.FromSeconds(5));
        check(!backend.IsActive && routing.CurrentState == RoutingState.Stopped &&
              !viewModel.FilteredApps.Single(item => item.Name == added.Name).IsSelected && backend.AddedPaths.Count == 0,
            "stop cancels a pending live addition before publication");

        await viewModel.StartStopCommand.ExecuteAsync(null);
        row = viewModel.FilteredApps.Single(item => item.Name == added.Name);
        backend.BeforeAdd = null;
        await viewModel.SetApplicationSelectedAsync(row, true);
        var reloaded = new ApplicationState(root, state.ExecutablePath, state.DataDirectory);
        await new SettingsStore(reloaded).LoadAsync();
        check(row.IsSelected && row.CanToggleSelection && !row.IsEditable && backend.IsActive &&
              backend.StartCount == 2 && backend.AddedPaths.SequenceEqual(new[] { newExe }) &&
              viewModel.ProcessGroups.Count == 2 &&
              reloaded.Settings.Routing.ApplicationRules.TryGetValue(row.SourceKey, out var saved) &&
              saved.Executables.SequenceEqual(new[] { newExe }),
            "successful live selection adds only the new app, saves it and keeps the same backend session running");
        await viewModel.StartStopCommand.ExecuteAsync(null);
        await viewModel.StartStopCommand.ExecuteAsync(null);
        check(backend.LastRequest!.ExecutablePaths.Contains(newExe),
            "the next routing session starts with the newly saved app");

        var thirdDirectory = Directory.CreateDirectory(Path.Combine(root, "Live Third"));
        var thirdExe = Path.Combine(thirdDirectory.FullName, "third.exe");
        await File.WriteAllTextAsync(thirdExe, "test executable");
        row.IsExpanded = true;
        var listChanges = new List<NotifyCollectionChangedAction>();
        void RecordChange(object? sender, NotifyCollectionChangedEventArgs args) => listChanges.Add(args.Action);
        viewModel.FilteredApps.CollectionChanged += RecordChange;
        await viewModel.AddApplicationExecutableAsync(thirdExe);
        await viewModel.AddApplicationExecutableAsync(thirdExe);
        viewModel.FilteredApps.CollectionChanged -= RecordChange;
        var thirdRow = viewModel.FilteredApps.Single(item => item.InstallPath == thirdExe);
        check(listChanges.SequenceEqual(new[] { NotifyCollectionChangedAction.Add }) &&
              viewModel.FilteredApps.Contains(row) && row.IsExpanded,
            "adding an application inserts one row and preserves the existing expanded row");
        await new SettingsStore(reloaded).LoadAsync();
        check(viewModel.AddApplicationFileCommand.CanExecute(null) && thirdRow.CanToggleSelection && !thirdRow.IsSelected &&
              backend.AddedPaths.SequenceEqual(new[] { newExe }) && reloaded.Settings.Routing.ManualApplicationTargets.ContainsKey(thirdRow.SourceKey) &&
              !reloaded.Settings.Routing.ApplicationRules.ContainsKey(thirdRow.SourceKey),
            "adding an executable during routing saves one unchecked entry for subsequent live selection");
        var publishing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var published = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.BeforeAdd = _ =>
        {
            publishing.SetResult();
            return published.Task;
        };
        var inFlight = viewModel.SetApplicationSelectedAsync(thirdRow, true);
        await publishing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var stopping = viewModel.StartStopCommand.ExecuteAsync(null);
        var stopWaitedForUpdate = !stopping.IsCompleted && !thirdRow.IsSelected;
        published.SetResult();
        await Task.WhenAll(inFlight, stopping).WaitAsync(TimeSpan.FromSeconds(5));
        await new SettingsStore(reloaded).LoadAsync();
        check(stopWaitedForUpdate && !backend.IsActive && routing.CurrentState == RoutingState.Stopped &&
              backend.AddedPaths.SequenceEqual(new[] { newExe, thirdExe }) &&
              reloaded.Settings.Routing.ApplicationRules.TryGetValue(thirdRow.SourceKey, out var savedThird) &&
              savedThird.Executables.SequenceEqual(new[] { thirdExe }),
            "stop waits for a rule already being published and preserves the completed selection");
    }

    private static async Task CheckLiveApplicationRemovalAsync(string root, string originalExe, string manualExe,
        string uncheckedExe, Action<bool, string> check)
    {
        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(root, "live-removal"));
        var store = new SettingsStore(state);
        var backend = new FakeBackend();
        var routing = new RoutingManager(new ProcessRouter(backend), state);
        var original = new InstalledApp { Name = "Original", InstallPath = Path.GetDirectoryName(originalExe)! };
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp> { original }) };
        using var viewModel = new MainViewModel(state, routing, store, catalog);
        await viewModel.InitializeAsync();
        var discovered = viewModel.FilteredApps.Single();
        await viewModel.SetApplicationSelectedAsync(discovered, true);
        foreach (var executable in new[] { originalExe, manualExe, uncheckedExe })
            await viewModel.AddApplicationExecutableAsync(executable);

        var shared = viewModel.FilteredApps.Single(item => item.InstallPath == originalExe);
        var manual = viewModel.FilteredApps.Single(item => item.InstallPath == manualExe);
        var uncheckedRow = viewModel.FilteredApps.Single(item => item.InstallPath == uncheckedExe);
        await viewModel.SetApplicationSelectedAsync(shared, true);
        await viewModel.SetApplicationSelectedAsync(manual, true);
        await viewModel.StartStopCommand.ExecuteAsync(null);

        check(manual.CanRemove && shared.CanRemove && uncheckedRow.CanRemove && !discovered.CanRemove,
            "only manually supplied entries offer removal during routing");
        var listChanges = new List<NotifyCollectionChangedAction>();
        void RecordChange(object? sender, NotifyCollectionChangedEventArgs args) => listChanges.Add(args.Action);
        viewModel.FilteredApps.CollectionChanged += RecordChange;
        await viewModel.RemoveApplicationEntryAsync(uncheckedRow);
        await viewModel.RemoveApplicationEntryAsync(shared);
        viewModel.FilteredApps.CollectionChanged -= RecordChange;
        check(!viewModel.FilteredApps.Contains(uncheckedRow) && !viewModel.FilteredApps.Contains(shared) &&
              listChanges.Count == 2 && listChanges.All(action => action == NotifyCollectionChangedAction.Remove) &&
              backend.RemovedPaths.Count == 0 && discovered.IsSelected,
            "removing unchecked or shared entries removes only those rows and preserves the rules used by other applications");

        var settingsBeforeFailure = await File.ReadAllTextAsync(store.FileFullName);
        backend.BeforeRemove = _ => throw new IOException("simulated native removal failure");
        await viewModel.RemoveApplicationEntryAsync(manual);
        check(viewModel.FilteredApps.Contains(manual) && manual.IsSelected && manual.CanRemove && backend.IsActive &&
              viewModel.ApplicationSelectionStatusText.Contains("移除", StringComparison.Ordinal) &&
              viewModel.ApplicationSelectionStatusText.Contains("失败", StringComparison.Ordinal) &&
              await File.ReadAllTextAsync(store.FileFullName) == settingsBeforeFailure,
            "a failed hot removal preserves the selected entry and persisted settings for retry");

        backend.BeforeRemove = null;
        await viewModel.RemoveApplicationEntryAsync(manual);
        var reloaded = new ApplicationState(root, state.ExecutablePath, state.DataDirectory);
        await new SettingsStore(reloaded).LoadAsync();
        check(viewModel.FilteredApps.Single() == discovered && discovered.IsSelected && backend.IsActive &&
              backend.StartCount == 1 && backend.RemovedPaths.SequenceEqual(new[] { manualExe }) &&
              !routing.CurrentProcessNames.Contains(Path.GetFileName(manualExe)) &&
              reloaded.Settings.Routing.ManualApplicationTargets.Count == 0 &&
              reloaded.Settings.Routing.ApplicationRules.Count == 1,
            "hot removal withdraws the exclusive executable rule and persists removal without restarting");
        await viewModel.StartStopCommand.ExecuteAsync(null);
    }

    private static async Task CheckManualApplicationDirectoryRoutingAsync(string root, Action<bool, string> check)
    {
        var fixture = Path.Combine(root, "manual-app-scope");
        var dataDirectory = Path.Combine(fixture, "settings");
        var applicationDirectory = Path.Combine(fixture, "application");
        var nestedDirectory = Path.Combine(applicationDirectory, "nested");
        var legacyDirectory = Path.Combine(fixture, "legacy");
        Directory.CreateDirectory(nestedDirectory);
        Directory.CreateDirectory(legacyDirectory);
        var primary = Path.Combine(applicationDirectory, "application.exe");
        var sibling = Path.Combine(applicationDirectory, "helper.exe");
        var nested = Path.Combine(nestedDirectory, "worker.exe");
        var legacyPrimary = Path.Combine(legacyDirectory, "selected.exe");
        var legacySibling = Path.Combine(legacyDirectory, "unselected.exe");
        foreach (var executable in new[] { primary, sibling, nested, legacyPrimary, legacySibling })
            await File.WriteAllTextAsync(executable, "test executable");

        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), dataDirectory);
        var store = new SettingsStore(state);
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp>()) };
        var applicationSource = $"file|{primary}";
        var legacySource = $"directory|{legacyDirectory}";
        await LoadPathProfileAsync(store, state.Settings, new() { [legacySource] = [legacyPrimary] });

        using (var viewModel = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state),
                   store, catalog))
        {
            await viewModel.InitializeAsync();
            await viewModel.AddApplicationExecutableAsync(primary);
            var row = viewModel.FilteredApps.Single(app => app.SourceKey == applicationSource);
            await viewModel.SetApplicationSelectedAsync(row, true);
            check(row.IsSelected && !row.IncludeDirectory && row.LaunchExecutablePath == primary &&
                  row.RuleGroup?.Processes.Select(process => process.FullPath).SequenceEqual(new[] { primary }) == true,
                "adding an application uses its chosen executable for launch and selects only that executable for routing");

            await viewModel.SetApplicationDirectoryRoutingAsync(row, true);
            check(row.IncludeDirectory && row.RoutingDirectory == applicationDirectory && row.LaunchExecutablePath == primary &&
                  row.RuleGroup?.Processes.Select(process => process.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                      .SetEquals(new[] { primary, sibling, nested }) == true,
                "enabling directory routing includes sibling and nested executables and keeps the chosen launch executable");
            await viewModel.SetApplicationAutoStartAsync(row, true);
        }

        var reloaded = new ApplicationState(root, state.ExecutablePath, dataDirectory);
        var reloadedStore = new SettingsStore(reloaded);
        await reloadedStore.LoadAsync();
        check(reloaded.Settings.Routing.ApplicationLaunch.TryGetValue(applicationSource, out var savedLaunch) &&
              savedLaunch.AutoStart && savedLaunch.RoutingDirectory == applicationDirectory,
            "directory routing and automatic launch are persisted for the manually added application");

        using var reopened = new MainViewModel(reloaded, new RoutingManager(new ProcessRouter(new FakeBackend()), reloaded),
            reloadedStore, catalog);
        await reopened.InitializeAsync();
        var reopenedRow = reopened.FilteredApps.Single(app => app.SourceKey == applicationSource);
        check(reopenedRow.IsSelected && reopenedRow.Executables.Count == 0,
            "restoring a directory group does not need a recursive preview scan before auto-start");
        reopenedRow.IsExpanded = true;
        await reopened.ShowApplicationDetailsAsync(reopenedRow);
        check(reopenedRow.IsSelected && reopenedRow.IncludeDirectory && reopenedRow.RoutingDirectory == applicationDirectory &&
              reopenedRow.RuleGroup?.Processes.Select(process => process.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                  .SetEquals(new[] { primary, sibling, nested }) == true,
            "reopening the application restores the recursive routing scope");
        var legacyRow = reopened.FilteredApps.Single(app => app.SourceKey == legacySource);
        check(legacyRow.IsSelected && legacyRow.RuleGroup?.Processes.Select(process => process.FullPath)
                  .SequenceEqual(new[] { legacyPrimary }) == true,
            "reloading the new application settings preserves the exact executable scope of a legacy directory rule");

        await reopened.SetApplicationDirectoryRoutingAsync(reopenedRow, false);
        await reloadedStore.LoadAsync();
        check(!reopenedRow.IncludeDirectory && reopenedRow.RuleGroup?.Processes.Select(process => process.FullPath)
                  .SequenceEqual(new[] { primary }) == true &&
              reloaded.Settings.Routing.ApplicationLaunch[applicationSource].AutoStart,
            "disabling directory routing returns to the selected executable and preserves automatic launch");
    }

    private static async Task CheckApplicationLaunchStartsRoutingAsync(string root, Action<bool, string> check)
    {
        const string proxyPort = "17815";
        const string startFailure = "simulated routing start failure";
        var fixture = Path.Combine(root, "launch-starts-routing");
        Directory.CreateDirectory(fixture);
        var firstPath = Path.Combine(fixture, "first.exe");
        var secondPath = Path.Combine(fixture, "second.exe");
        await File.WriteAllTextAsync(firstPath, "test executable");
        await File.WriteAllTextAsync(secondPath, "test executable");

        var routingRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingStart = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeBackend
        {
            BeforeStart = token =>
            {
                routingRequested.SetResult();
                return pendingStart.Task.WaitAsync(token);
            }
        };
        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), fixture);
        state.Settings.Routing.AutoStart = false;
        state.Settings.Routing.ProxyPort = proxyPort;
        var routing = new RoutingManager(new ProcessRouter(backend), state);
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp>()) };
        using var viewModel = new MainViewModel(state, routing, new SettingsStore(state), catalog);
        await viewModel.InitializeAsync();
        await viewModel.AddApplicationExecutableAsync(firstPath);
        await viewModel.AddApplicationExecutableAsync(secondPath);
        var first = viewModel.FilteredApps.Single(row => row.InstallPath == firstPath);
        var second = viewModel.FilteredApps.Single(row => row.InstallPath == secondPath);
        await viewModel.LaunchOrRestartApplicationAsync(first);
        check(!first.CanLaunch && backend.StartCount == 0, "an unchecked application cannot start routing");

        await viewModel.SetApplicationSelectedAsync(first, true);
        await viewModel.SetApplicationSelectedAsync(second, true);
        check(first.CanLaunch && second.CanLaunch && routing.CurrentState == RoutingState.Stopped,
            "checked applications offer their launch actions while routing is stopped");

        var launch = viewModel.LaunchOrRestartApplicationAsync(first);
        try
        {
            await routingRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            check(routing.CurrentState == RoutingState.Starting && backend.LastRequest is { } request &&
                  request.Proxy.Host == "127.0.0.1" && request.Proxy.Port == 17815 &&
                  request.ExecutablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[] { firstPath, secondPath }),
                "a launch action starts routing with the configured endpoint and checked applications");
            check(!first.CanLaunch && !second.CanLaunch &&
                  viewModel.LaunchOrRestartApplicationAsync(second).IsCompletedSuccessfully && backend.StartCount == 1,
                "routing startup temporarily disables all row launch actions");
        }
        finally
        {
            pendingStart.TrySetException(new IOException(startFailure));
            await launch.WaitAsync(TimeSpan.FromSeconds(5));
        }

        check(routing.CurrentState == RoutingState.Stopped && first.CanLaunch && second.CanLaunch &&
              first.SelectionMessage.Contains(startFailure, StringComparison.Ordinal),
            "a failed routing start reports the failure on the clicked row and allows retrying");
        viewModel.BeginShutdown();
        await viewModel.LaunchOrRestartApplicationAsync(first);
        check(!first.CanLaunch && !second.CanLaunch && backend.StartCount == 1,
            "shutdown disables application launch actions and prevents starting routing");
    }

    private static async Task CheckCodexRelocationAsync(string root, Action<bool, string> check)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "codex-relocation")).FullName;
        var oldRoot = Path.Combine(fixture, "old-install");
        var newRoot = Directory.CreateDirectory(Path.Combine(fixture, "new-install")).FullName;
        var oldFile = Path.Combine(oldRoot, "previous", "Codex.exe");
        var current = Path.Combine(Directory.CreateDirectory(Path.Combine(newRoot, "current")).FullName, "codex.exe");
        const string identity = "appx|Test.Codex|Main";
        await File.WriteAllTextAsync(current, "synthetic Codex fixture");
        foreach (var migrate in new[] { false, true })
        {
            var state = new ApplicationState(root, current, Path.Combine(fixture, migrate ? "convert" : "legacy"));
            var routing = state.Settings.Routing;
            routing.ApplicationDirectories.Add(oldRoot);
            routing.SelectedApplicationIdentities[oldRoot] = [identity];
            state.Settings.DataVersion = migrate ? 0 : 1;
            var store = new SettingsStore(state);
            await LoadPathProfileAsync(store, state.Settings, new() { ["app|" + oldRoot] = [oldFile] });
            routing = state.Settings.Routing;
            var catalog = new FakeDiscovery
            {
                Discover = _ => Task.FromResult(new List<InstalledApp>
                {
                    new() { Name = "Codex", InstallPath = newRoot, ExePath = current, HasDedicatedDirectory = true,
                        IdentityKeys = { identity } }
                })
            };
            var backend = new FakeBackend();
            using var vm = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state), store, catalog);
            var started = await vm.StartIfConfiguredAsync();
            var expected = migrate ? ProcessPathRules.DirectoryKey(newRoot) : current;
            check(started && backend.ActiveRules.Keys.SequenceEqual(new[] { expected }) &&
                  routing.ApplicationDirectories.SequenceEqual(new[] { newRoot }) &&
                  routing.SelectedApplicationExecutableNames[newRoot].Equals("codex.exe", StringComparison.OrdinalIgnoreCase),
                $"Codex relocation recovers the registered basename from a deleted path after a layout change (migration={migrate})");
            await vm.StartStopCommand.ExecuteAsync(null);
        }
    }

    private static async Task CheckDirectoryRulesAsync(string root, Action<bool, string> check)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "directory-rules")).FullName;
        var install = Directory.CreateDirectory(Path.Combine(fixture, "Desktop")).FullName;
        var auxiliary = Directory.CreateDirectory(Path.Combine(fixture, "AppData", "helpers")).FullName;
        var shared = Path.Combine(fixture, "shared.exe");
        var launcher = Path.Combine(install, "Desktop.exe");
        var obsolete = Path.Combine(install, "app-1.0", "git-remote-https.exe");
        var key = $"app|{install}";
        const string identity = "shortcut:11:Desktop.lnk";
        await File.WriteAllTextAsync(launcher, "launcher");
        await File.WriteAllTextAsync(shared, "shared");
        InstalledApp Discover(string directory) => new()
        {
            Name = "Desktop", InstallPath = directory, HasDedicatedDirectory = true,
            ExePath = Path.Combine(directory, "Desktop.exe"), IdentityKeys = { identity }
        };
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp> { Discover(install) }) };
        ApplicationState NewState(string name) => new(fixture, Path.Combine(fixture, "NPP.exe"), Path.Combine(fixture, name));
        var state = NewState("migration");
        var settings = new SettingsStore(state);
        var old = state.Settings.Routing;
        old.AutoStart = true;
        old.ApplicationDirectories.Add(install);
        old.SelectedApplicationIdentities[install] = [identity];
        old.SelectedApplicationExecutableNames[install] = "Desktop.exe";
        old.Advanced.IncludeChildProcesses = false;
        await LoadPathProfileAsync(settings, state.Settings, new() { [key] = [obsolete, shared] });
        old = state.Settings.Routing;
        var legacy = await File.ReadAllTextAsync(settings.FileFullName);
        var backend = new FakeBackend();
        using (var vm = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state), settings, catalog))
        {
            await using (var blocked = File.Open(settings.FileFullName, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                check(await vm.StartIfConfiguredAsync() && state.Settings.DataVersion == 0 &&
                      old.ApplicationRules[key].Directories.Count == 0 &&
                      backend.LastRequest!.ExecutablePaths.SequenceEqual(new[] { shared }) && backend.LastRequest.DirectoryPaths.Count == 0,
                    "a locked profile keeps legacy exact paths active and leaves the migration pending");
            }
            check(await File.ReadAllTextAsync(settings.FileFullName) == legacy,
                "failed migration does not prune obsolete paths or write the completion flag");
            await vm.StartStopCommand.ExecuteAsync(null);
        }

        await settings.LoadAsync();
        var directoryKey = ProcessPathRules.DirectoryKey(install);
        using (var vm = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state), settings, catalog))
        {
            check(await vm.StartIfConfiguredAsync() && state.Settings.DataVersion == 1 &&
                  backend.LastRequest!.DirectoryPaths.SequenceEqual(new[] { install }) &&
                  backend.LastRequest.ExecutablePaths.SequenceEqual(new[] { shared }) &&
                  backend.ActiveRules[directoryKey] == key && backend.ActiveRules[shared] == key,
                "retry converts the missing version subtree before auto-start and retains external EXEs");
            check(await File.ReadAllTextAsync(settings.FileFullName + ".bak") == legacy,
                "automatic startup keeps the original pre-upgrade backup");
            var row = vm.FilteredApps.Single();
            var updated = Path.Combine(Directory.CreateDirectory(Path.Combine(install, "different-build")).FullName, "git.exe");
            await File.WriteAllTextAsync(updated, "new helper");
            row.IsExpanded = true;
            await vm.ShowApplicationDetailsAsync(row);
            check(row.Executables.Any(file => file.FullPath == updated) && backend.ActiveRules.Count == 2,
                "the application preview refreshes independently of the installed directory rule");
            var previous = await File.ReadAllTextAsync(settings.FileFullName);
            backend.BeforeAdd = _ => throw new IOException("rejected rule set");
            await vm.ChangeGroupPathAsync(row, auxiliary, directory: true, remove: false);
            check(backend.ActiveRules.Count == 2 && row.RuleGroup!.RoutingRule!.Directories.Count == 1 &&
                  previous == await File.ReadAllTextAsync(settings.FileFullName),
                "failed live directory addition keeps active, displayed and persisted rules unchanged");
            backend.BeforeAdd = null;
            await vm.ChangeGroupPathAsync(row, auxiliary, directory: true, remove: false);
            check(backend.ActiveRules[ProcessPathRules.DirectoryKey(auxiliary)] == key,
                "the same group accepts an independent auxiliary directory during a session");
            await vm.StartStopCommand.ExecuteAsync(null);
        }

        await settings.LoadAsync();
        var before = await File.ReadAllTextAsync(settings.FileFullName);
        using (var vm = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state), settings, catalog))
        {
            await vm.InitializeAsync();
            check(vm.FilteredApps.Single().RuleGroup!.RoutingRule!.Directories.SequenceEqual(new[] { install, auxiliary }) &&
                  await File.ReadAllTextAsync(settings.FileFullName) == before,
                "the second startup reads saved scopes directly without rerunning conversion");
            await vm.StartIfConfiguredAsync();
            var moved = Path.Combine(fixture, "Relocated");
            Directory.Move(install, moved);
            catalog.Discover = _ => Task.FromResult(new List<InstalledApp> { Discover(moved) });
            backend.BeforeAdd = _ => throw new IOException("rejected relocation");
            await vm.RefreshAppsCommand.ExecuteAsync(null);
            check(backend.ActiveRules.ContainsKey(directoryKey) && vm.FilteredApps.Single().InstallPath == install,
                "a failed hot relocation leaves the original application selected and active");
            backend.BeforeAdd = null;
            await vm.RefreshAppsCommand.ExecuteAsync(null);
            var movedRow = vm.FilteredApps.Single();
            check(!backend.ActiveRules.ContainsKey(directoryKey) && movedRow.IsSelected && movedRow.InstallPath == moved &&
                  backend.ActiveRules[ProcessPathRules.DirectoryKey(moved)] == movedRow.SourceKey &&
                  backend.ActiveRules[ProcessPathRules.DirectoryKey(auxiliary)] == movedRow.SourceKey &&
                  backend.ActiveRules[shared] == movedRow.SourceKey,
                "relocation replaces the install root and keeps auxiliary scopes in the same logical group");
            await vm.ChangeGroupPathAsync(movedRow, auxiliary, directory: true, remove: true);
            check(!backend.ActiveRules.ContainsKey(ProcessPathRules.DirectoryKey(auxiliary)) &&
                  backend.ActiveRules.Count == 2, "live directory removal keeps the other rules");
            await vm.StartStopCommand.ExecuteAsync(null);
            Directory.Move(moved, install);
        }

        var skipped = NewState("skipped");
        var skippedStore = new SettingsStore(skipped);
        Directory.CreateDirectory(Path.GetDirectoryName(skippedStore.FileFullName)!);
        await File.WriteAllTextAsync(skippedStore.FileFullName, legacy);
        await skippedStore.LoadAsync();
        check(skipped.Settings.DataVersion == 0 && skipped.Settings.Routing.ApplicationRules[key].Directories.Count == 0 &&
              skipped.Settings.Routing.ApplicationRules[key].Executables.SequenceEqual(new[] { obsolete, shared }),
            "ordinary profile reading keeps exact legacy paths independently of the one-release conversion");
        skipped.Settings.DataVersion = 1;
        catalog.Discover = _ => Task.FromResult(new List<InstalledApp> { Discover(install) });
        using var exact = new MainViewModel(skipped, new RoutingManager(new ProcessRouter(backend), skipped), skippedStore, catalog);
        check(await exact.StartIfConfiguredAsync() && backend.ActiveRules.Keys.SequenceEqual(new[] { shared }),
            "without the migration entry point the legacy profile uses exact paths");
        await exact.StartStopCommand.ExecuteAsync(null);
    }

    private static async Task CheckManualRuleMigrationAsync(string root, Action<bool, string> check)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(root, "manual-migration")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(fixture, "folder")).FullName;
        var fixedRoot = Directory.CreateDirectory(Path.Combine(fixture, "fixed")).FullName;
        var helpers = Directory.CreateDirectory(Path.Combine(fixture, "helpers")).FullName;
        var shared = Directory.CreateDirectory(Path.Combine(fixture, "shared")).FullName;
        var primary = Path.Combine(fixture, "main.exe");
        var exact = Path.Combine(fixture, "standalone.exe");
        var helper = Path.Combine(helpers, "worker.exe");
        var single = Path.Combine(fixedRoot, "single.exe");
        var folderFile = Path.Combine(folder, "nested.exe");
        var sharedFile = Path.Combine(shared, "app.exe");
        foreach (var path in new[] { primary, exact, helper, single, folderFile, sharedFile })
            await File.WriteAllTextAsync(path, "test");
        var state = new ApplicationState(root, primary, Path.Combine(fixture, "profile"));
        var store = new SettingsStore(state);
        var routing = state.Settings.Routing;
        routing.ManualApplicationTargets["directory|" + folder] = null;
        routing.ManualApplicationTargets["directory|" + fixedRoot] = [single];
        routing.ManualApplicationTargets["file|" + primary] = null;
        routing.ApplicationLaunch["file|" + primary] = new ApplicationLaunchPreferences { RoutingDirectory = helpers };
        routing.ManualApplicationTargets["file|" + exact] = null;
        routing.ApplicationDirectories.Add(shared);
        routing.SelectedApplicationIdentities[shared] = ["shared-id"];
        await LoadPathProfileAsync(store, state.Settings, new()
        {
            ["directory|" + folder] = [folderFile],
            ["directory|" + fixedRoot] = [single],
            ["file|" + primary] = [primary, helper],
            ["file|" + exact] = [exact],
            ["app|" + shared] = [sharedFile]
        });
        var catalog = new FakeDiscovery
        {
            Discover = _ => Task.FromResult(new List<InstalledApp>
            {
                new() { Name = "Shared", InstallPath = shared, ExePath = sharedFile, IdentityKeys = { "shared-id" } }
            })
        };
        var backend = new FakeBackend();
        using var vm = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state), store, catalog);
        check(await vm.StartIfConfiguredAsync() && backend.LastRequest!.DirectoryPaths
                  .ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(new[] { folder, helpers }) &&
              backend.LastRequest.ExecutablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase)
                  .SetEquals(new[] { primary, exact, single, sharedFile }),
            "migration distinguishes a whole folder, file plus directory, fixed list, exact file and unconfirmed install");
        var row = vm.FilteredApps.Single(item => item.InstallPath == folder);
        var extra = Path.Combine(fixture, "extra.exe");
        await File.WriteAllTextAsync(extra, "extra");
        await vm.ChangeGroupPathAsync(row, extra, directory: false, remove: false);
        check(backend.ActiveRules[extra] == row.SourceKey &&
              backend.ActiveRules[ProcessPathRules.DirectoryKey(folder)] == row.SourceKey,
            "an extra exact EXE belongs to the selected directory group");
        await vm.ChangeGroupPathAsync(row, extra, directory: false, remove: true);
        check(!backend.ActiveRules.ContainsKey(extra) && row.IsSelected,
            "removing an extra exact path preserves its directory group");
        await vm.StartStopCommand.ExecuteAsync(null);
    }

    private static async Task CheckApplicationRelocationAsync(string root, Action<bool, string> check)
    {
        const string displayName = "Same application name";
        const string stableIdentity = "appx|TestPublisher.MoveableApp|Main";
        const string otherIdentity = "appx|AnotherPublisher.SameName|Main";
        const string primaryName = "application.exe";
        const string replacementName = "replacement.exe";
        const string extraName = "helper.exe";
        var fixture = Path.Combine(root, "application-relocation");
        var settingsDirectory = Path.Combine(fixture, "settings");
        var originalDirectory = Path.Combine(fixture, "app-1.0");
        var updatedDirectory = Path.Combine(fixture, "app-2.0");
        var nextDirectory = Path.Combine(fixture, "app-3.0");
        var otherDirectory = Path.Combine(fixture, "same-name");
        var externalExecutable = Path.Combine(fixture, "external.exe");

        string ExecutableIn(string directory, string name) => Path.Combine(directory, "bin", name);
        InstalledApp AppIn(string directory, string identity, string executableName = primaryName) => new()
        {
            Name = displayName,
            InstallPath = directory,
            ExePath = ExecutableIn(directory, executableName),
            IdentityKeys = { identity }
        };

        async Task WriteApplicationAsync(string directory)
        {
            Directory.CreateDirectory(Path.Combine(directory, "bin"));
            await File.WriteAllTextAsync(ExecutableIn(directory, primaryName), "test executable");
            await File.WriteAllTextAsync(ExecutableIn(directory, extraName), "unselected helper");
        }

        void RemoveApplication(string directory)
        {
            File.Delete(ExecutableIn(directory, primaryName));
            File.Delete(ExecutableIn(directory, extraName));
            Directory.Delete(Path.Combine(directory, "bin"));
            Directory.Delete(directory);
        }

        await WriteApplicationAsync(originalDirectory);
        await File.WriteAllTextAsync(externalExecutable, "explicitly selected external executable");
        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), settingsDirectory);
        var store = new SettingsStore(state);
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp> { AppIn(originalDirectory, stableIdentity) }) };
        string originalSourceKey;
        using (var original = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state), store, catalog))
        {
            await original.InitializeAsync();
            var row = original.FilteredApps.Single();
            await original.SetApplicationSelectedAsync(row, true);
            var group = original.ProcessGroups.Single();
            originalSourceKey = group.SourceKey;
            check(group.Processes.All(process => process.FileName != extraName),
                "an installation with an unconfirmed root defaults to its declared executable");
            group.Processes.Add(new ProcessEntry { FullPath = externalExecutable });
            await original.SaveSettingsAsync();
        }

        check(state.Settings.Routing.SelectedApplicationIdentities.TryGetValue(originalDirectory, out var identities) &&
              identities.Contains(stableIdentity, StringComparer.OrdinalIgnoreCase),
            "selecting an installed application saves its stable identity alongside the install directory");
        check(state.Settings.Routing.SelectedApplicationExecutableNames.TryGetValue(originalDirectory, out var executableName) &&
              string.Equals(executableName, primaryName, StringComparison.OrdinalIgnoreCase),
            "selecting an installed application saves the basename of its registered primary executable");

        await WriteApplicationAsync(updatedDirectory);
        await File.WriteAllTextAsync(ExecutableIn(updatedDirectory, replacementName), "different registered executable");
        await WriteApplicationAsync(otherDirectory);
        RemoveApplication(originalDirectory);

        var rejected = new ApplicationState(root, state.ExecutablePath, Path.Combine(fixture, "rejected-settings"));
        rejected.Settings.Routing.ApplicationDirectories.Add(originalDirectory);
        rejected.Settings.Routing.SelectedApplicationIdentities[originalDirectory] = [stableIdentity];
        rejected.Settings.Routing.SelectedApplicationExecutableNames[originalDirectory] = primaryName;
        var rejectedStore = new SettingsStore(rejected);
        await LoadPathProfileAsync(rejectedStore, rejected.Settings,
            new() { [originalSourceKey] = [ExecutableIn(originalDirectory, primaryName)] });
        catalog.Discover = _ => Task.FromResult(new List<InstalledApp>
        {
            AppIn(updatedDirectory, stableIdentity, replacementName)
        });
        using (var changedExecutable = new MainViewModel(rejected,
                   new RoutingManager(new ProcessRouter(new FakeBackend()), rejected), rejectedStore, catalog))
        {
            await changedExecutable.InitializeAsync();
            check(!changedExecutable.FilteredApps.Single().IsSelected && changedExecutable.ProcessGroups.Count == 0,
                "a matching identity cannot restore selection when the declared primary executable has changed names");
        }
        await rejectedStore.LoadAsync();
        check(rejected.Settings.Routing.ApplicationDirectories.Count == 0 &&
              rejected.Settings.Routing.ApplicationRules.Count == 0 &&
              rejected.Settings.Routing.SelectedApplicationIdentities.Count == 0 &&
              rejected.Settings.Routing.SelectedApplicationExecutableNames.Count == 0,
            "a mismatched primary executable leaves no stale automatic rule once every original executable is missing");

        var reloaded = new ApplicationState(root, state.ExecutablePath, settingsDirectory);
        var reloadedStore = new SettingsStore(reloaded);
        await reloadedStore.LoadAsync();
        var currentDirectory = updatedDirectory;
        catalog.Discover = _ => Task.FromResult(new List<InstalledApp>
        {
            AppIn(otherDirectory, otherIdentity),
            AppIn(currentDirectory, stableIdentity)
        });
        var backend = new FakeBackend();
        using var reopened = new MainViewModel(reloaded, new RoutingManager(new ProcessRouter(backend), reloaded),
            reloadedStore, catalog);
        await reopened.InitializeAsync();
        var relocated = reopened.FilteredApps.Single(row => row.InstallPath == updatedDirectory);
        check(relocated.IsSelected && !reopened.FilteredApps.Single(row => row.InstallPath == otherDirectory).IsSelected,
            "startup restores a moved application's selection by identity even when another application uses the same display name");

        var expected = new[] { ExecutableIn(updatedDirectory, primaryName), externalExecutable };
        check(relocated.Executables.Select(process => process.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(expected),
            "startup rebases the selected nested executable and preserves external membership without adding an unselected helper");
        await reopened.StartStopCommand.ExecuteAsync(null);
        check(backend.LastRequest?.ExecutablePaths.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected) == true,
            "routing starts with the relocated executable paths");
        await reopened.StartStopCommand.ExecuteAsync(null);

        await reopened.WaitForActiveOperationAsync();
        var persisted = new ApplicationState(root, state.ExecutablePath, settingsDirectory);
        var persistedStore = new SettingsStore(persisted);
        await persistedStore.LoadAsync();
        check(persisted.Settings.Routing.ApplicationDirectories.SequenceEqual(new[] { updatedDirectory }, StringComparer.OrdinalIgnoreCase) &&
              persisted.Settings.Routing.ApplicationRules.Count == 1 &&
              persisted.Settings.Routing.ApplicationRules.TryGetValue(relocated.SourceKey, out var savedPaths) &&
              savedPaths.Executables.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected) &&
              persisted.Settings.Routing.SelectedApplicationIdentities.Count == 1 &&
              persisted.Settings.Routing.SelectedApplicationIdentities.ContainsKey(updatedDirectory) &&
              persisted.Settings.Routing.SelectedApplicationExecutableNames.Count == 1 &&
              persisted.Settings.Routing.SelectedApplicationExecutableNames.TryGetValue(updatedDirectory, out var savedName) &&
              string.Equals(savedName, primaryName, StringComparison.OrdinalIgnoreCase),
            "startup persists the relocated directory, paths, identity, and primary executable name without retaining the old rule");

        await WriteApplicationAsync(nextDirectory);
        File.Delete(ExecutableIn(updatedDirectory, replacementName));
        RemoveApplication(updatedDirectory);
        currentDirectory = nextDirectory;
        await reopened.RefreshAppsCommand.ExecuteAsync(null);
        var refreshed = reopened.FilteredApps.Single(row => row.InstallPath == nextDirectory);
        check(refreshed.IsSelected && reopened.FilteredApps.All(row => row.InstallPath != updatedDirectory) &&
              refreshed.Executables.Select(process => process.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
                  .SetEquals(new[] { ExecutableIn(nextDirectory, primaryName), externalExecutable }),
            "refresh while routing is stopped moves the selected rules to the latest install directory");
    }

    private static async Task CheckLegacyApplicationRelocationAsync(string root, Action<bool, string> check)
    {
        const string executableName = "registered.exe";
        var fixture = Path.Combine(root, "legacy-application-relocation");
        var oldPath = Path.Combine(fixture, "app-1.0.0");
        var newPath = Path.Combine(fixture, "app-2.0.0");
        var ambiguousPath = Path.Combine(fixture, "app-3.0.0");
        var newExecutable = Path.Combine(newPath, executableName);
        foreach (var installation in new[] { newPath, ambiguousPath })
        {
            Directory.CreateDirectory(installation);
            await File.WriteAllTextAsync(Path.Combine(installation, executableName), "test executable");
        }
        await File.WriteAllTextAsync(Path.Combine(newPath, "helper.exe"), "unselected helper");

        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(fixture, "settings"));
        var store = new SettingsStore(state);
        async Task RestoreLegacyFixtureAsync()
        {
            state.Settings.Routing.ApplicationDirectories = [oldPath];
            await LoadPathProfileAsync(store, state.Settings,
                new() { [$"app|{oldPath}"] = [Path.Combine(oldPath, executableName)] });
        }
        await RestoreLegacyFixtureAsync();

        InstalledApp Discover(string path) => new()
        {
            Name = "Legacy application",
            InstallPath = path,
            ExePath = Path.Combine(path, executableName)
        };

        var catalog = new FakeDiscovery
        {
            Discover = _ => Task.FromResult(new List<InstalledApp> { Discover(newPath), Discover(ambiguousPath) })
        };
        using (var ambiguous = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state),
                   store, catalog))
        {
            await ambiguous.InitializeAsync();
            check(ambiguous.FilteredApps.Count == 2 && ambiguous.FilteredApps.All(row => !row.IsSelected),
                "neither versioned folder is selected when a legacy path-only rule matches two registered executables");
        }
        await store.LoadAsync();
        check(state.Settings.Routing.ApplicationDirectories.Count == 0 && state.Settings.Routing.ApplicationRules.Count == 0,
            "an ambiguous legacy rule is removed when its original executable is gone");

        await RestoreLegacyFixtureAsync();
        catalog.Discover = _ => Task.FromResult(new List<InstalledApp> { Discover(newPath) });
        using var relocated = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state),
            store, catalog);
        await relocated.InitializeAsync();
        var row = relocated.FilteredApps.Single();
        check(row.IsSelected && row.InstallPath == newPath &&
              row.Executables.Select(process => process.FullPath).SequenceEqual(new[] { newExecutable }) &&
              state.Settings.Routing.ApplicationDirectories.SequenceEqual(new[] { newPath }),
            "a legacy path-only rule recovers a unique versioned sibling without adding an unselected executable");
    }

    private static async Task CheckStaleApplicationRulesAsync(string root, Action<bool, string> check)
    {
        var fixture = Path.Combine(root, "stale-application-rules");
        var survivingDirectory = Path.Combine(fixture, "installed");
        var removedDirectory = Path.Combine(fixture, "removed");
        var survivingExecutable = Path.Combine(survivingDirectory, "primary.exe");
        var removedSibling = Path.Combine(survivingDirectory, "removed-sibling.exe");
        var removedExecutable = Path.Combine(removedDirectory, "gone.exe");
        var manualExecutable = Path.Combine(fixture, "manual.exe");
        var manualTarget = $"file|{manualExecutable}";
        const string survivingIdentity = "appx|TestPublisher.Installed|Main";
        Directory.CreateDirectory(survivingDirectory);
        await File.WriteAllTextAsync(survivingExecutable, "test executable");
        await File.WriteAllTextAsync(manualExecutable, "unchecked manual executable");

        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(fixture, "settings"));
        var store = new SettingsStore(state);
        var survivingGroup = $"app|{survivingDirectory}";
        var removedGroup = $"app|{removedDirectory}";
        state.Settings.Routing.ApplicationDirectories = [survivingDirectory, removedDirectory];
        state.Settings.Routing.SelectedApplicationIdentities[survivingDirectory] = [survivingIdentity];
        state.Settings.Routing.SelectedApplicationIdentities[removedDirectory] = ["appx|TestPublisher.Removed|Main"];
        state.Settings.Routing.SelectedApplicationExecutableNames[survivingDirectory] = "primary.exe";
        state.Settings.Routing.SelectedApplicationExecutableNames[removedDirectory] = "gone.exe";
        state.Settings.Routing.ManualApplicationTargets[manualTarget] = null;
        await LoadPathProfileAsync(store, state.Settings, new()
        {
            [survivingGroup] = [survivingExecutable, removedSibling],
            [removedGroup] = [removedExecutable]
        });

        var catalog = new FakeDiscovery
        {
            Discover = _ => Task.FromResult(new List<InstalledApp>
            {
                new()
                {
                    Name = "Installed application",
                    InstallPath = survivingDirectory,
                    ExePath = survivingExecutable,
                    IdentityKeys = { survivingIdentity }
                }
            })
        };
        using var viewModel = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state),
            store, catalog);
        using var occupiedExecutable = File.Open(survivingExecutable, FileMode.Open, FileAccess.Read, FileShare.None);
        await viewModel.InitializeAsync();
        var survivingRow = viewModel.FilteredApps.Single(row => !row.IsManualEntry);
        check(survivingRow.IsSelected &&
              survivingRow.Executables.Select(process => process.FullPath).SequenceEqual(new[] { survivingExecutable }),
            "startup keeps an exclusively opened executable and prunes its deleted sibling");

        await store.LoadAsync();
        var routing = state.Settings.Routing;
        check(routing.ApplicationDirectories.SequenceEqual(new[] { survivingDirectory }) &&
              routing.ApplicationRules.Count == 1 &&
              routing.ApplicationRules.TryGetValue(survivingGroup, out var survivingPaths) &&
              survivingPaths.Executables.SequenceEqual(new[] { survivingExecutable }) &&
              routing.SelectedApplicationIdentities.Keys.SequenceEqual(new[] { survivingDirectory }) &&
              routing.SelectedApplicationExecutableNames.Keys.SequenceEqual(new[] { survivingDirectory }),
            "startup saves the surviving application paths and removes the absent app's stale rule and metadata");
        check(routing.ManualApplicationTargets.ContainsKey(manualTarget) &&
              viewModel.FilteredApps.Single(row => row.IsManualEntry) is { IsSelected: false } manualRow &&
              manualRow.SourceKey == manualTarget,
            "stale automatic application cleanup retains an unchecked manual target definition");
    }

    private static async Task CheckMissingManualTargetsAsync(string root, Action<bool, string> check)
    {
        var fixture = Path.Combine(root, "missing-manual-targets");
        var keptFolder = Path.Combine(fixture, "kept-empty-folder");
        var keptFolderKey = $"directory|{keptFolder}";
        var uncheckedFolder = Path.Combine(fixture, "unchecked-folder");
        var uncheckedFile = Path.Combine(fixture, "unchecked.exe");
        var selectedFile = Path.Combine(fixture, "selected.exe");
        Directory.CreateDirectory(keptFolder);
        Directory.CreateDirectory(uncheckedFolder);
        await File.WriteAllTextAsync(uncheckedFile, "unchecked manual executable");
        await File.WriteAllTextAsync(selectedFile, "checked manual executable");

        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(fixture, "settings"));
        var store = new SettingsStore(state);
        state.Settings.Routing.ManualApplicationTargets[keptFolderKey] = null;
        state.Settings.Routing.ManualApplicationTargets[$"directory|{Path.Combine(fixture, "missing-folder")}"] = null;
        state.Settings.Routing.ManualApplicationTargets[$"file|{Path.Combine(fixture, "missing.exe")}"] = null;
        await store.SaveOrThrowAsync();

        async Task<RoutingPreferences> ReadSavedRoutingAsync()
        {
            var saved = new ApplicationState(root, state.ExecutablePath, state.DataDirectory);
            await new SettingsStore(saved).LoadAsync();
            return saved.Settings.Routing;
        }

        var backend = new FakeBackend();
        var catalog = new FakeDiscovery { Discover = _ => Task.FromResult(new List<InstalledApp>()) };
        using var viewModel = new MainViewModel(state, new RoutingManager(new ProcessRouter(backend), state),
            store, catalog);
        await viewModel.InitializeAsync();
        var savedAtStart = await ReadSavedRoutingAsync();
        check(viewModel.FilteredApps.Single() is { IsSelected: false } keptRow &&
              keptRow.SourceKey == keptFolderKey &&
              savedAtStart.ManualApplicationTargets.Keys.SequenceEqual(new[] { keptFolderKey }),
            "startup removes missing unchecked manual folders and files from the list and settings while keeping an existing empty folder");

        await viewModel.AddApplicationDirectoryAsync(uncheckedFolder);
        await viewModel.AddApplicationExecutableAsync(uncheckedFile);
        await viewModel.AddApplicationExecutableAsync(selectedFile);
        var selectedRow = viewModel.FilteredApps.Single(row => row.InstallPath == selectedFile);
        await viewModel.SetApplicationSelectedAsync(selectedRow, true);
        await viewModel.StartStopCommand.ExecuteAsync(null);
        check(backend.IsActive && backend.LastRequest?.ExecutablePaths.SequenceEqual(new[] { selectedFile }) == true,
            "manual cleanup fixture starts routing with the checked executable");

        Directory.Delete(uncheckedFolder);
        File.Delete(uncheckedFile);
        File.Delete(selectedFile);
        await viewModel.RefreshAppsCommand.ExecuteAsync(null);
        await viewModel.WaitForActiveOperationAsync();
        var savedWhileRunning = await ReadSavedRoutingAsync();
        check(viewModel.FilteredApps.Select(row => row.SourceKey).ToHashSet(StringComparer.OrdinalIgnoreCase)
                  .SetEquals(new[] { keptFolderKey, selectedRow.SourceKey }) &&
              viewModel.FilteredApps.Single(row => row.SourceKey == selectedRow.SourceKey).IsSelected &&
              savedWhileRunning.ManualApplicationTargets.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                  .SetEquals(new[] { keptFolderKey, selectedRow.SourceKey }) &&
              savedWhileRunning.ApplicationRules.TryGetValue(selectedRow.SourceKey, out var activePaths) &&
              activePaths.Executables.SequenceEqual(new[] { selectedFile }) && backend.IsActive,
            "refresh during routing removes missing unchecked manual targets and keeps the checked rule active");

        await viewModel.StartStopCommand.ExecuteAsync(null);
        await viewModel.WaitForActiveOperationAsync();
        var savedAfterStop = await ReadSavedRoutingAsync();
        check(!backend.IsActive && viewModel.FilteredApps.Single().SourceKey == keptFolderKey &&
              savedAfterStop.ManualApplicationTargets.Keys.SequenceEqual(new[] { keptFolderKey }) &&
              savedAfterStop.ApplicationRules.Count == 0,
            "stopping routing cleans the checked manual target that went missing and keeps the existing empty folder");
    }

    private static async Task CheckApplicationListOrderingAsync(string root, Action<bool, string> check)
    {
        var fixture = Path.Combine(root, "application-list-order");
        var firstFile = Path.Combine(fixture, "B tool.exe");
        var lastFile = Path.Combine(fixture, "Y tool.exe");
        var firstFolder = Path.Combine(fixture, "A folder");
        var lastFolder = Path.Combine(fixture, "Z folder");
        var firstApp = Path.Combine(fixture, "A app");
        var lastApp = Path.Combine(fixture, "Z app");
        foreach (var executable in new[]
                 {
                     firstFile, lastFile, Path.Combine(firstFolder, "folder.exe"), Path.Combine(lastFolder, "folder.exe"),
                     Path.Combine(firstApp, "app.exe"), Path.Combine(lastApp, "app.exe")
                 })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(executable)!);
            await File.WriteAllTextAsync(executable, "test executable");
        }

        var state = new ApplicationState(root, Path.Combine(root, "NPP.exe"), Path.Combine(fixture, "settings"));
        var store = new SettingsStore(state);
        var catalog = new FakeDiscovery
        {
            Discover = _ => Task.FromResult(new List<InstalledApp>
            {
                new() { Name = "Z app", InstallPath = lastApp },
                new() { Name = "A app", InstallPath = firstApp }
            })
        };
        using var viewModel = new MainViewModel(state, new RoutingManager(new ProcessRouter(new FakeBackend()), state),
            store, catalog);
        await viewModel.InitializeAsync();
        await viewModel.AddApplicationDirectoryAsync(lastFolder);
        await viewModel.AddApplicationDirectoryAsync(firstFolder);
        await viewModel.AddApplicationExecutableAsync(lastFile);
        await viewModel.AddApplicationExecutableAsync(firstFile);

        IEnumerable<string> Names() => viewModel.FilteredApps.Select(row => row.Name);
        Task SelectAsync(string path, bool selected) =>
            viewModel.SetApplicationSelectedAsync(viewModel.FilteredApps.Single(row => row.InstallPath == path), selected);

        check(Names().SequenceEqual(new[] { "B tool.exe", "Y tool.exe", "A folder", "Z folder", "A app", "Z app" }),
            "unchecked executable, folder, and discovered app groups each sort by name");

        await SelectAsync(lastApp, true);
        await SelectAsync(lastFile, true);
        await SelectAsync(firstFolder, true);
        check(Names().SequenceEqual(new[] { "A folder", "Y tool.exe", "Z app", "B tool.exe", "Z folder", "A app" }) &&
              viewModel.FilteredApps.Take(3).All(row => row.IsSelected),
            "checking rows moves them into one name-sorted group ahead of every unchecked kind");

        await SelectAsync(firstFolder, false);
        check(Names().SequenceEqual(new[] { "Y tool.exe", "Z app", "B tool.exe", "A folder", "Z folder", "A app" }) &&
              !viewModel.FilteredApps[3].IsSelected,
            "unchecking a row returns it to the right place in its source group");
    }
}

internal sealed class FakeDiscovery : IAppDiscoveryService
{
    public required Func<CancellationToken, Task<List<InstalledApp>>> Discover { get; set; }
    public Task<List<InstalledApp>> DiscoverInstalledAppsAsync(CancellationToken cancellationToken = default) => Discover(cancellationToken);
}

internal sealed class FakeBackend : IRoutingBackend
{
    public bool IsActive { get; private set; }
    public int StartCount { get; private set; }
    public RoutingRequest? LastRequest { get; private set; }
    public Func<CancellationToken, Task>? BeforeStart { get; init; }
    public Func<CancellationToken, Task>? BeforeAdd { get; set; }
    public Func<CancellationToken, Task>? BeforeRemove { get; set; }
    public List<string> AddedPaths { get; } = [];
    public List<string> RemovedPaths { get; } = [];
    public Dictionary<string, string> ActiveRules { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FailStop { get; set; }
    public RuleDownload[] RuleDownloads { get; set; } = [];
    public IReadOnlyList<RuleDownload> ReadRuleDownloads() => RuleDownloads;
    public async Task StartAsync(RoutingRequest request, CancellationToken cancellationToken)
    {
        StartCount++;
        LastRequest = request;
        if (BeforeStart is { } beforeStart)
            await beforeStart(cancellationToken);
        ActiveRules = new(request.RuleOwners, StringComparer.OrdinalIgnoreCase);
        IsActive = true;
    }
    public Task StopAsync()
    {
        if (FailStop) throw new IOException("simulated stop failure");
        IsActive = false;
        return Task.CompletedTask;
    }
    public async Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (BeforeAdd is { } beforeAdd)
            await beforeAdd(cancellationToken);
        AddedPaths.AddRange(paths);
    }
    public async Task ReplaceRulesAsync(IReadOnlyDictionary<string, string> rules, CancellationToken cancellationToken)
    {
        var added = rules.Keys.Except(ActiveRules.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
        var removed = ActiveRules.Keys.Except(rules.Keys, StringComparer.OrdinalIgnoreCase).ToArray();
        if (added.Length > 0 && BeforeAdd != null) await BeforeAdd(cancellationToken);
        if (removed.Length > 0 && BeforeRemove != null) await BeforeRemove(cancellationToken);
        AddedPaths.AddRange(added);
        RemovedPaths.AddRange(removed);
        ActiveRules = new(rules, StringComparer.OrdinalIgnoreCase);
    }
    public async Task RemoveExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (BeforeRemove is { } beforeRemove)
            await beforeRemove(cancellationToken);
        RemovedPaths.AddRange(paths);
    }
    public TrafficSnapshot ReadTraffic() => default;
}
