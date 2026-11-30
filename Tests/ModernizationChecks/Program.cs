using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using NPP.Configuration;
using NPP.Models;
using NPP.Routing;
using NPP.Routing.Connectivity;
using NPP.Routing.Interop;

var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine($"PASS: {message}");
    passed++;
}
async Task Reject<T>(Func<Task> action, string message) where T : Exception
{
    try { await action(); }
    catch (T) { Check(true, message); return; }
    throw new InvalidOperationException(message);
}

var numberedVersion = ApplicationVersion.Parse("1.1.10+build.123");
Check(numberedVersion.Version == "1.1.10" && numberedVersion.BuildNumber == "123" &&
      numberedVersion.Format() == "1.1.10（Build 123）",
    "build identity is visible without changing the release version");
var retryVersion = ApplicationVersion.Parse("1.2.0-rc.1+vendor.build.456.2");
Check(retryVersion.Version == "1.2.0-rc.1" && retryVersion.BuildNumber == "456.2",
    "CI retries and existing metadata preserve the release identity");
Check(numberedVersion.Format("1.2.0") == "1.2.0（Build 123）",
    "installed package version and application build identity are displayed together");
Check(ApplicationVersion.Parse("1.1.10").Format() == "1.1.10" &&
      ApplicationVersion.Parse("1.1.10+abcdef").BuildNumber is null &&
      ApplicationVersion.Parse("1.1.10-build.7").BuildNumber is null,
    "direct VS builds and unrelated metadata do not invent a build number");
Check(ApplicationVersion.FromAssembly(null).Version == "未知",
    "missing assembly metadata has a safe display fallback");

var results = Path.GetFullPath(Path.Combine("Tests", "results"));
var root = Path.GetFullPath(Path.Combine(results, "Modernization-" + Guid.NewGuid().ToString("N")));
if (!root.StartsWith(results + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Tests must stay within their result directory.");
Directory.CreateDirectory(root);
var application = Path.Combine(root, "application");
Directory.CreateDirectory(application);
var localData = Path.Combine(root, "profile");
Check(ApplicationData.Resolve(application, localData) == Path.Combine(localData, "NPP") && !Directory.Exists(localData),
    "startup can resolve its data location before performing background import IO");
var previousData = Path.Combine(localData, "NetchX", "NPP");
Directory.CreateDirectory(Path.Combine(previousData, "data"));
Directory.CreateDirectory(Path.Combine(previousData, "clients", "v2rayN", "guiConfigs"));
var previousSettings = """
{
  "RunAtStartup": false, "ExitWhenClosed": true, "MinimizeWhenStarted": true,
  "StartWhenOpened": false, "StartEmbeddedClientWhenOpened": false,
  "LiteProxyHost": "127.0.0.2", "LiteProxyPort": "10809", "UseLocalhostOverride": false,
  "SelectedAppPaths": ["C:\\Applications\\Example"],
  "LiteProcessGroups": { "C:\\Applications\\Example": ["C:\\Applications\\Example\\example.exe"] },
  "Redirector": { "FilterUDP": false, "FilterParent": true, "BypassLan": false, "DNSHost": "8.8.8.8:5353" },
  "Server": [{"Type": 999, "UnknownProtocol": true}], "TUNTAP": {"Obsolete": true}
}
""";
File.WriteAllText(Path.Combine(previousData, "data", "settings.json"), previousSettings);
File.WriteAllText(Path.Combine(previousData, "clients", "v2rayN", "guiConfigs", "settings.json"), "saved nodes");
var data = ApplicationData.Prepare(application, localData);
Check(data == Path.Combine(localData, "NPP"), "normal execution uses the new NPP data directory");
var importedNodes = Path.Combine(data, "clients", "v2rayN", "guiConfigs", "settings.json");
Check(File.ReadAllText(importedNodes) == "saved nodes", "node data is copied without rewriting the old profile");
Check(File.ReadAllText(Path.Combine(previousData, "data", "settings.json")) == previousSettings,
    "the import preserves the previous settings source");
File.Delete(importedNodes);
ApplicationData.Prepare(application, localData);
Check(!File.Exists(importedNodes), "the one-time import does not resurrect intentionally removed node files");

var state = new ApplicationState(application, Path.Combine(application, "NPP.exe"), data);
var store = new SettingsStore(state);
await store.LoadAsync();
Check(!state.Settings.RunAtStartup && !state.Settings.Routing.AutoStart && !state.Settings.Nodes.AutoStart && state.Settings.ExitWhenClosed,
    "startup choices survive the settings schema upgrade");
Check(state.Settings.Routing.ProxyHost == "127.0.0.2" && state.Settings.Routing.ProxyPort == "10809" &&
      !state.Settings.Routing.UseLocalhost && !state.Settings.Routing.Advanced.EnableUdp &&
      state.Settings.Routing.Advanced.IncludeChildProcesses && !state.Settings.Routing.Advanced.BypassLan &&
      state.Settings.Routing.Advanced.DnsServer == "8.8.8.8:5353", "proxy and advanced routing options migrate to feature preferences");
Check(state.Settings.Routing.ApplicationDirectories.Count == 1 &&
      state.Settings.Routing.ProcessGroups["app|C:\\Applications\\Example"].Single() == "C:\\Applications\\Example\\example.exe",
    "selected applications and full process paths survive the schema upgrade");
using (var settings = JsonDocument.Parse(File.ReadAllText(store.FileFullName)))
{
    Check(settings.RootElement.GetProperty("schemaVersion").GetInt32() == 1 &&
          settings.RootElement.TryGetProperty("routing", out _) && settings.RootElement.TryGetProperty("nodes", out _) &&
          !settings.RootElement.TryGetProperty("Server", out _) && !settings.RootElement.TryGetProperty("TUNTAP", out _) &&
          !settings.RootElement.TryGetProperty("LiteProxyHost", out _), "only the new configuration schema is written");
}
Check(File.ReadAllText(Path.Combine(data, "data", "settings.pre-v1.json")) == previousSettings,
    "the original flat settings are backed up before conversion");
state.Settings.Routing.ProxyPort = "19090";
await store.SaveOrThrowAsync();
var reloaded = new ApplicationState(application, state.ExecutablePath, data);
await new SettingsStore(reloaded).LoadAsync();
Check(reloaded.Settings.Routing.ProxyPort == "19090", "subsequent loads use the new model directly");
File.WriteAllText(store.FileFullName, "invalid json");
await store.LoadAsync();
using (JsonDocument.Parse(File.ReadAllText(store.FileFullName + ".bak"))) { }
Check(state.Settings.Routing.ProxyPort == "10809", "corrupt primary settings recover without corrupting the valid backup");
File.WriteAllText(store.FileFullName, "{\"schemaVersion\":999}");
await Reject<NotSupportedException>(() => store.LoadAsync(), "a newer schema is never silently downgraded");
Check(File.ReadAllText(store.FileFullName) == "{\"schemaVersion\":999}", "unsupported settings remain untouched");
var incompleteState = new ApplicationState(application, state.ExecutablePath, Path.Combine(root, "missing-schema"));
var incompleteStore = new SettingsStore(incompleteState);
Directory.CreateDirectory(Path.GetDirectoryName(incompleteStore.FileFullName)!);
var missingSchema = "{\"routing\":{\"proxyPort\":\"19191\"},\"nodes\":{\"autoStart\":false}}";
File.WriteAllText(incompleteStore.FileFullName, missingSchema);
await Reject<InvalidDataException>(() => incompleteStore.LoadAsync(),
    "current-shaped settings without a schema marker are not overwritten with imported defaults");
Check(File.ReadAllText(incompleteStore.FileFullName) == missingSchema, "incomplete current settings remain available for recovery");
var lockedState = new ApplicationState(application, state.ExecutablePath, Path.Combine(root, "locked-persistence"));
var lockedStore = new SettingsStore(lockedState);
Directory.CreateDirectory(Path.GetDirectoryName(lockedStore.FileFullName)!);
File.WriteAllText(lockedStore.FileFullName, previousSettings);
File.WriteAllText(lockedStore.FileFullName + ".bak", previousSettings.Replace("10809", "19898"));
var initialSettings = lockedState.Settings;
using (var lockedFile = new FileStream(lockedStore.FileFullName, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    await Reject<IOException>(() => lockedStore.LoadAsync(), "a valid settings file with blocked persistence reports a write failure");
    Check(ReferenceEquals(initialSettings, lockedState.Settings),
        "failed conversion cannot replace application state with a stale backup");
}
var invalidLanguage = new AppSettings { Language = "not/a-language" };
invalidLanguage.Normalize();
Check(invalidLanguage.Language == "System", "invalid imported language tags cannot prevent application startup");
var snapshotState = new ApplicationState(application, state.ExecutablePath, Path.Combine(root, "persisted-snapshot"));
snapshotState.Settings.RunAtStartup = false;
snapshotState.Settings.Routing.ApplicationDirectories = Enumerable.Range(0, 2000).Select(index => new string('a', 100) + index).ToList();
var snapshotStore = new SettingsStore(snapshotState);
var pendingSave = snapshotStore.SaveOrThrowAsync();
snapshotState.Settings.RunAtStartup = true;
await pendingSave;
using (var savedSnapshot = JsonDocument.Parse(File.ReadAllText(snapshotStore.FileFullName)))
    Check(snapshotStore.PersistedRunAtStartup == savedSnapshot.RootElement.GetProperty("runAtStartup").GetBoolean(),
        "startup rollback uses the committed snapshot rather than mutable in-memory settings");

var portable = Path.Combine(root, "portable");
Directory.CreateDirectory(Path.Combine(portable, "current"));
File.WriteAllText(Path.Combine(portable, ".portable"), string.Empty);
var portableData = ApplicationData.Prepare(Path.Combine(portable, "current"), localData);
Check(portableData == portable && !File.Exists(Path.Combine(portable, "data", "settings.json")),
    "a portable instance remains isolated from the installed profile");
var blocked = Path.Combine(root, "blocked-data");
File.WriteAllText(blocked, "not a directory");
var unwritable = new SettingsStore(new ApplicationState(application, state.ExecutablePath, blocked));
await Reject<IOException>(() => unwritable.LoadAsync(), "initial persistence failure is propagated instead of starting with unsaved defaults");

var executable = Path.Combine(root, "程序 [1]+.exe");
var originalOptions = new RoutingOptions { EnableUdp = false, IncludeChildProcesses = true };
var request = new RoutingRequest(new ProxyEndpoint("127.0.0.1", 10808), [executable, executable.ToUpperInvariant()], originalOptions);
var backend = new FakeBackend();
var router = new ProcessRouter(backend);
await Reject<ArgumentException>(() => router.StartAsync(request with { ExecutablePaths = ["relative.exe"] }),
    "relative executable rules never reach the native backend");
await Reject<ArgumentException>(() => router.StartAsync(request with { ExecutablePaths = [] }),
    "an empty process selection cannot enable routing");
await Reject<ArgumentException>(() => router.StartAsync(request with { Proxy = new ProxyEndpoint("127.0.0.1", 0) }),
    "invalid proxy ports are rejected before native startup");
await Reject<ArgumentException>(() => router.StartAsync(request with { Options = new RoutingOptions { DnsServer = "fe80::1%3" } }),
    "scoped DNS addresses cannot reach the native resolver");
await router.StartAsync(request);
originalOptions.EnableUdp = true;
Check(backend.Request!.ExecutablePaths.Count == 1 && !backend.Request.Options.EnableUdp,
    "running sessions hold a deduplicated snapshot of the routing preferences");
await Reject<InvalidOperationException>(() => router.StartAsync(request), "a running session cannot be reconfigured in place");
Check(backend.StartCount == 1 && !router.IsStopped, "a rejected second start does not stop the current session");
await router.StopAsync();
Check(router.IsStopped && router.ReadTraffic() == default, "stopping a session releases its backend state");
var partial = new FakeBackend { FailStart = true };
var partialRouter = new ProcessRouter(partial);
await Reject<IOException>(() => partialRouter.StartAsync(request), "a failed start propagates its error");
Check(partialRouter.IsStopped && partial.StopCount == 1, "partial startup is cleaned before returning to stopped state");
partial.FailStop = true;
await Reject<AggregateException>(() => partialRouter.StartAsync(request), "cleanup failure is reported together with startup failure");
Check(!partialRouter.IsStopped, "a failed cleanup cannot report a stopped session");
partial.FailStop = false;
await partialRouter.StopAsync();
Check(partialRouter.IsStopped, "a failed cleanup can be retried");

var api = new FakeApi();
Check(WindowsRoutingPlatform.NeedsDriverInstall(true, false, "1.5.0", "1.5.0"),
    "an existing driver file with missing service registration remains repairable");
Check(WindowsRoutingPlatform.NeedsDriverInstall(false, true, "1.5.0", null),
    "a registered service with a missing driver file is repaired");
Check(!WindowsRoutingPlatform.NeedsDriverInstall(true, true, "1.5.0", "1.5.1") &&
      !WindowsRoutingPlatform.NeedsDriverInstall(true, true, "1.5.0", "1.5.0"),
    "a healthy compatible installed driver is left intact");
Check(WindowsRoutingPlatform.NeedsDriverInstall(true, true, "1.5.1", "1.5.0") &&
      WindowsRoutingPlatform.NeedsDriverInstall(true, true, "1.5.1", "2.0.0"),
    "driver upgrades and incompatible major versions request installation");
var prepared = false;
var unresolvedNative = new NativeProcessRedirector([application], new FakeApi(),
    _ => { prepared = true; return Task.CompletedTask; },
    (_, _) => Task.FromException<IPAddress>(new IOException("unresolvable proxy")));
await Reject<IOException>(() => new ProcessRouter(unresolvedNative).StartAsync(request),
    "an unresolvable proxy is reported before driver preparation");
Check(!prepared, "invalid proxy destinations cannot install drivers or modify firewall state");
var native = new NativeProcessRedirector([application, Path.Combine(data, "clients")], api,
    _ => Task.CompletedTask, (_, _) => Task.FromResult(IPAddress.Loopback));
var normalized = request.Normalize() with { Options = new RoutingOptions { EnableUdp = false, IncludeChildProcesses = true } };
await native.StartAsync(normalized, CancellationToken.None);
Check(api.Values[RedirectorOption.FilterTcp] == "true" && api.Values[RedirectorOption.FilterUdp] == "false" &&
      api.Values[RedirectorOption.FilterDns] == "false" && api.Values[RedirectorOption.ProcessIsolation] == "true",
    "strict process isolation is preserved and DNS interception follows the UDP setting");
Check(api.Values[RedirectorOption.FilterLoopback] == "false" && api.Values[RedirectorOption.FilterIcmp] == "false" &&
      api.Values[RedirectorOption.IncludeChildren] == "true" && api.Values[RedirectorOption.FilterLan] == "false",
    "the new backend preserves child-process and LAN routing policy");
Check(api.Options.First(option => option == RedirectorOption.ClearRules) is RedirectorOption.ClearRules &&
      api.Options.IndexOf(RedirectorOption.ClearRules) < api.Options.IndexOf(RedirectorOption.AddProcessRule),
    "previous native rules are cleared before installing the next process rules");
Check(native.ReadTraffic() == new TrafficSnapshot(10, 20), "traffic counters are available through the new routing API");
await native.StopAsync();
Check(!native.IsActive && api.ShutdownCount == 1, "native shutdown is called once for an active session");
var failedApi = new FakeApi { InitializeResult = false };
var failedNative = new NativeProcessRedirector([application], failedApi, _ => Task.CompletedTask,
    (_, _) => Task.FromResult(IPAddress.Loopback));
await Reject<InvalidOperationException>(() => new ProcessRouter(failedNative).StartAsync(normalized),
    "native initialization failure is exposed to the routing controller");
Check(!failedNative.IsActive && failedApi.ShutdownCount == 0,
    "a native initialization failure does not double-free resources already cleaned by aio_init");
using var startupCancellation = new CancellationTokenSource();
var canceledApi = new FakeApi { OnInitialize = startupCancellation.Cancel };
var canceledNative = new NativeProcessRedirector([application], canceledApi, _ => Task.CompletedTask,
    (_, _) => Task.FromResult(IPAddress.Loopback));
await Reject<OperationCanceledException>(() => new ProcessRouter(canceledNative).StartAsync(normalized, startupCancellation.Token),
    "cancellation during native initialization is propagated");
Check(!canceledNative.IsActive && canceledApi.ShutdownCount == 1,
    "cancellation after initialization releases the newly active native session");
Check((int)RedirectorOption.ProcessIsolation == 8 && (int)RedirectorOption.ClearRules == 16 &&
      typeof(RedirectorApi).GetMethod("ShutdownNative", BindingFlags.NonPublic | BindingFlags.Static)!.ReturnType == typeof(void),
    "the managed option values and shutdown signature match the native ABI");
var processRule = ProcessPathRules.ForExecutable(executable);
Check(Regex.IsMatch(executable, processRule, RegexOptions.IgnoreCase) && !Regex.IsMatch(executable + ".extra", processRule),
    "process rules escape metacharacters and match an exact executable path");
Check(!Regex.IsMatch(application + "-sibling\\app.exe", ProcessPathRules.ForDirectory(application)),
    "self-bypass rules do not bypass a sibling directory with the same prefix");

// Configuration-only ABI calls do not install a driver or enable interception.
var realApi = new RedirectorApi();
try
{
    Check(realApi.Set(RedirectorOption.ClearRules, string.Empty) &&
          realApi.Set(RedirectorOption.AddProcessRule, processRule) &&
          realApi.Set(RedirectorOption.AddBypassRule, ProcessPathRules.ForDirectory(application)),
        "the real C++ configuration ABI accepts escaped Unicode process and directory rules");
}
finally { realApi.Set(RedirectorOption.ClearRules, string.Empty); }
Check(typeof(ProcessRouter).Assembly.GetTypes().All(type => !(type.Namespace?.StartsWith("Netch", StringComparison.Ordinal) ?? false)),
    "the routing assembly contains no old namespaces or compatibility types");
Console.WriteLine($"{passed} modernization checks passed. Results: {root}");

sealed class FakeBackend : IRoutingBackend
{
    public bool IsActive { get; private set; }
    public bool FailStart { get; set; }
    public bool FailStop { get; set; }
    public int StartCount { get; private set; }
    public int StopCount { get; private set; }
    public RoutingRequest? Request { get; private set; }
    public Task StartAsync(RoutingRequest request, CancellationToken token)
    {
        StartCount++; Request = request; IsActive = true;
        if (FailStart) throw new IOException("simulated startup failure");
        return Task.CompletedTask;
    }
    public Task StopAsync()
    {
        StopCount++;
        if (FailStop) throw new IOException("simulated stop failure");
        IsActive = false;
        return Task.CompletedTask;
    }
    public TrafficSnapshot ReadTraffic() => default;
}

sealed class FakeApi : IRedirectorApi
{
    public Dictionary<RedirectorOption, string> Values { get; } = [];
    public List<RedirectorOption> Options { get; } = [];
    public bool InitializeResult { get; set; } = true;
    public Action? OnInitialize { get; set; }
    public int ShutdownCount { get; private set; }
    public bool Set(RedirectorOption option, string value) { Values[option] = value; Options.Add(option); return true; }
    public bool Initialize() { OnInitialize?.Invoke(); return InitializeResult; }
    public void Shutdown() => ShutdownCount++;
    public TrafficSnapshot ReadTraffic() => new(10, 20);
}
