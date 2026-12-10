using System.Net;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using NPP.Configuration;
using NPP.Crash;
using NPP.Models;
using NPP.Routing;
using NPP.Routing.Connectivity;
using NPP.Routing.Interop;
using NPP.Services;
using Serilog;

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

var numberedVersion = ApplicationVersion.Parse("1.1.10+123");
Check(numberedVersion.Version == "1.1.10" && numberedVersion.BuildNumber == "123" &&
      numberedVersion.Format() == "1.1.10（Build 123）" && numberedVersion.CompactText == "1.1.10+123",
    "build identity is visible without changing the release version");
var retryVersion = ApplicationVersion.Parse("1.2.0-rc.1+456.2");
Check(retryVersion.Version == "1.2.0-rc.1" && retryVersion.BuildNumber == "456.2" &&
      retryVersion.CompactText == "1.2.0-rc.1+456.2",
    "build retries preserve the release identity");
Check(ApplicationVersion.Parse("1.1.10+build.123") == numberedVersion &&
      ApplicationVersion.Parse("1.2.0-rc.1+vendor.build.456.2") == retryVersion,
    "legacy build metadata still displays its build number");
Check(numberedVersion.Format("1.2.0") == "1.2.0（Build 123）",
    "installed package version and application build identity are displayed together");
Check(ApplicationVersion.Parse("1.1.10").Format() == "1.1.10" &&
      ApplicationVersion.Parse("1.1.10").CompactText == "1.1.10" &&
      ApplicationVersion.Parse("1.1.10+abcdef").BuildNumber is null &&
      ApplicationVersion.Parse("1.1.10+123.abcdef").BuildNumber is null &&
      ApplicationVersion.Parse("1.1.10-build.7").BuildNumber is null,
    "versions without build metadata display the release version alone");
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
var previousLogs = Directory.CreateDirectory(Path.Combine(previousData, "logging")).FullName;
File.WriteAllText(Path.Combine(previousLogs, "application20261001.log"), "previous-profile log");
var applicationLogs = Directory.CreateDirectory(Path.Combine(application, "logging")).FullName;
File.WriteAllText(Path.Combine(applicationLogs, "application20261002.log"), "previous application-directory log");
var activeLogs = Directory.CreateDirectory(Path.Combine(ApplicationData.Resolve(application, localData), "logging")).FullName;
File.WriteAllText(Path.Combine(activeLogs, "application.log"), "old log");
File.WriteAllText(Path.Combine(activeLogs, "application20261101.log"), "old daily log");
File.WriteAllText(Path.Combine(activeLogs, "application-notes.log"), "unrelated log");
var data = ApplicationData.Prepare(application, localData);
var sessionLogs = new SessionLogFiles(data);
sessionLogs.DeletePreviousLogs();
Check(data == Path.Combine(localData, "NPP"), "normal execution uses the new NPP data directory");
Check(Directory.GetFiles(activeLogs).Select(Path.GetFileName).SequenceEqual(new[] { "application-notes.log" }),
    "startup removes old NPP logs, skips unrelated files, and does not import old logs");
var importedNodes = Path.Combine(data, "clients", "v2rayN", "guiConfigs", "settings.json");
Check(File.ReadAllText(importedNodes) == "saved nodes", "node data is copied without rewriting the old profile");
Check(File.ReadAllText(Path.Combine(previousData, "data", "settings.json")) == previousSettings,
    "the import preserves the previous settings source");
File.Delete(importedNodes);
var lockedLog = Path.Combine(activeLogs, "application20261102.log");
File.WriteAllText(lockedLog, "locked log");
using (File.Open(lockedLog, FileMode.Open, FileAccess.Read, FileShare.Read))
{
    var otherLog = Path.Combine(activeLogs, "application20261103.log");
    File.WriteAllText(otherLog, "another old daily log");
    ApplicationData.Prepare(application, localData);
    sessionLogs.DeletePreviousLogs();
    Check(File.Exists(lockedLog) && !File.Exists(otherLog), "one locked log does not prevent cleanup of other logs");
}
sessionLogs.DeletePreviousLogs();
Check(!File.Exists(lockedLog), "startup retries cleanup after the one-time import and the file is unlocked");
Check(!File.Exists(importedNodes), "the one-time import does not resurrect intentionally removed node files");

var uiLogs = new UiLogSink();
var logging = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(uiLogs);
sessionLogs.AddFileSink(logging);
using (var logger = logging.CreateLogger())
{
    logger.ForContext("LogCategory", "代理连通").Information("代理连通测试成功");
    logger.Debug("{NativeOutput:l}", @"[Redirector][EventHandler][tcpProxyConnected][17][40][[2001:db8::1]:443][ok] C:\Apps\示例.exe");
    logger.Warning("{NativeOutput:l}", @"[Redirector][EventHandler][tcpProxyFailed][18][40][1.2.3.4:443][handshake] C:\Apps\示例.exe");
    logger.Debug("{NativeOutput:l}", "[Redirector][EventHandler][tcpClosed][18][40]");
    var summary = uiLogs.ReadSnapshot(false, false, -1, "")!.Entries;
    Check(summary.Count == 2 && summary[0].Category == "TCP 代理失败" && summary[1].Category == "代理连通",
        "the log summary shows actionable failures and named events without routine process noise");
    var issues = uiLogs.ReadSnapshot(true, true, -1, "40")!.Entries;
    Check(issues.Count == 1 && issues[0].Message.Contains("SOCKS5 握手失败"), "warnings can be filtered and searched by PID");
    var processLogs = uiLogs.ReadSnapshot(true, false, -1, "示例.exe")!.Entries;
    Check(processLogs.Count == 2 && processLogs[1].Message.Contains("示例.exe → [2001:db8::1]:443"),
        "process details show only relevant events with the executable name and IPv6 destination");
    logger.Warning("{NativeOutput:l}", @"[Redirector][EventHandler][tcpProxyFailed][19][40][1.2.3.4:443][targetConnect][0x05] C:\Apps\示例.exe");
    Check(uiLogs.ReadSnapshot(false, true, -1, "0x05")!.Entries.Single().Message.Contains("目标端口拒绝连接"),
        "SOCKS5 rejection codes are shown with the associated process and destination");
}
var firstLog = File.ReadAllText(sessionLogs.FindLatestFile()!);
Check(firstLog.Contains("tcpProxyFailed") && !firstLog.Contains("tcpProxyConnected"),
    "local logs keep warnings while successful per-connection details remain in memory");

var rollingSession = new SessionLogFiles(data);
var rollingConfiguration = new LoggerConfiguration();
rollingSession.AddFileSink(rollingConfiguration);
rollingSession.DeletePreviousLogs();
Check(sessionLogs.FindLatestFile() is null && rollingSession.FindLatestFile() is not null,
    "a new session removes the preceding session file and keeps its own file");
using (var logger = rollingConfiguration.CreateLogger())
{
    var payload = new string('x', 32 * 1024);
    for (var index = 0; index < 550; index++)
        logger.Information("{Index} {Payload}", index, payload);
}
var rollingFiles = new DirectoryInfo(activeLogs).GetFiles("application-session-*.log");
Check(rollingFiles.Length == 2 && rollingFiles.Sum(file => file.Length) < 11 * 1024 * 1024 &&
      File.ReadAllText(rollingSession.FindLatestFile()!).Contains("549 "),
    "size rollover retains the two newest files and continues saving new events");
new SessionLogFiles(data).DeletePreviousLogs();
Check(rollingSession.FindLatestFile() is null && File.Exists(Path.Combine(activeLogs, "application-notes.log")),
    "startup also removes the preceding session's rolled files while preserving unrelated files");

var crashFiles = new CrashLogFiles(data);
var crashTime = new DateTimeOffset(2026, 12, 10, 9, 15, 0, TimeSpan.FromHours(8));
var sampleCrash = """
    <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
      <EventData>
        <Data Name="AppPath">C:\NPP\current\NPP.exe</Data>
        <Data Name="AppVersion">1.6.0.69</Data>
        <Data Name="ProcessId">0x5A</Data>
        <Data Name="ProcessCreationTime">0x1DD86C27D148C51</Data>
        <Data Name="ModuleName">Microsoft.UI.Xaml.dll</Data>
        <Data Name="ExceptionCode">c000027b</Data>
      </EventData>
    </Event>
    """;
const string crashExecutable = @"c:\npp\current\npp.exe";
WindowsCrashEvents.ImportEvent(crashFiles, @"C:\Other\NPP.exe", crashTime, sampleCrash);
Check(!Directory.Exists(crashFiles.DirectoryPath), "Windows crash events for another executable path are ignored");
crashFiles.Write(90, 0x1DD86C27D148C51, crashTime, "1.6.0+69", "WinUI.UnhandledException",
    "System.InvalidOperationException: 示例异常\n   at NPP.Views.MainPage.ApplicationDetails_Expanding()");
WindowsCrashEvents.ImportEvent(crashFiles, crashExecutable, crashTime, sampleCrash);
new SessionLogFiles(data).DeletePreviousLogs();
var crashText = File.ReadAllText(Directory.GetFiles(crashFiles.DirectoryPath).Single());
Check(crashText.Contains("1.6.0+69") && crashText.Contains("示例异常") &&
      crashText.Contains("ApplicationDetails_Expanding") && !crashText.Contains("Application Error"),
    "a managed crash report survives session cleanup and retains its stack when Windows reports the same crash");

var secondCrash = sampleCrash.Replace("0x1DD86C27D148C51", "0x1DD86C27D148C52", StringComparison.Ordinal);
WindowsCrashEvents.ImportEvent(crashFiles, crashExecutable, crashTime, secondCrash);
WindowsCrashEvents.ImportEvent(crashFiles, crashExecutable, crashTime, secondCrash);
var crashReports = Directory.GetFiles(crashFiles.DirectoryPath);
Check(crashReports.Length == 2 && crashReports.Select(File.ReadAllText).Any(report =>
      report.Contains("Windows Application Error (Event 1000)") &&
      report.Contains("Microsoft.UI.Xaml.dll") && report.Contains("c000027b")),
    "Windows crash reports include the faulting module and exception code and distinguish process ID reuse");

var state = new ApplicationState(application, Path.Combine(application, "NPP.exe"), data);
var store = new SettingsStore(state);
var closePreferences = new AppSettings();
Check(closePreferences.ExitWhenClosed && closePreferences.ShouldExitOnClose(RoutingState.Stopped),
    "closing an idle routing window exits by default");
Check(new[] { RoutingState.Starting, RoutingState.Running, RoutingState.Stopping }
    .All(value => !closePreferences.ShouldExitOnClose(value)),
    "idle-close preference does not interrupt routing or a transition by default");
closePreferences.ExitWhenClosed = false;
Check(Enum.GetValues<RoutingState>().All(value => !closePreferences.ShouldExitOnClose(value)),
    "disabling close-to-exit minimizes to tray in every routing state");
var closeState = new ApplicationState(application, state.ExecutablePath, Path.Combine(root, "close-preferences"))
{
    Settings = new AppSettings { ExitWhenClosed = false }
};
var closeStore = new SettingsStore(closeState);
await closeStore.SaveOrThrowAsync();
await closeStore.LoadAsync();
Check(!closeState.Settings.ExitWhenClosed && !closeState.Settings.ShouldExitOnClose(RoutingState.Stopped),
    "the single close preference survives saving and loading when disabled");
File.WriteAllText(closeStore.FileFullName,
    """{"schemaVersion":1,"exitWhenClosed":false,"exitWhenRoutingStopped":true}""");
await closeStore.LoadAsync();
await closeStore.SaveOrThrowAsync();
using (var mergedCloseJson = JsonDocument.Parse(File.ReadAllText(closeStore.FileFullName)))
    Check(closeState.Settings.ExitWhenClosed && closeState.Settings.ShouldExitOnClose(RoutingState.Stopped) &&
          !closeState.Settings.ShouldExitOnClose(RoutingState.Running) &&
          !mergedCloseJson.RootElement.TryGetProperty("exitWhenRoutingStopped", out _),
        "legacy two-switch settings merge into the enabled single preference and drop the retired flag");
closeState.Settings.ExitWhenClosed = false;
await closeStore.SaveOrThrowAsync();
await closeStore.LoadAsync();
Check(!closeState.Settings.ExitWhenClosed, "the merged preference can subsequently be disabled without being re-enabled by migration");
File.WriteAllText(closeStore.FileFullName, """{"schemaVersion":1}""");
await closeStore.LoadAsync();
Check(closeState.Settings.ExitWhenClosed, "profiles without a close preference receive the enabled default");
Check(!new AppSettings().Nodes.AutoStart, "node clients do not start automatically in a new profile");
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
var featureState = new ApplicationState(application, state.ExecutablePath, Path.Combine(root, "node-feature"));
var featureStore = new SettingsStore(featureState);
Directory.CreateDirectory(Path.GetDirectoryName(featureStore.FileFullName)!);
File.WriteAllText(featureStore.FileFullName,
    """{"schemaVersion":1,"nodes":{"enabled":false,"autoStart":true},"routing":{"autoStart":false}}""");
await featureStore.LoadAsync();
await featureStore.SaveOrThrowAsync();
using (var featureJson = JsonDocument.Parse(File.ReadAllText(featureStore.FileFullName)))
    Check(!featureState.Settings.Nodes.AutoStart && !featureState.Settings.Routing.AutoStart &&
          !featureJson.RootElement.GetProperty("nodes").TryGetProperty("enabled", out _),
        "legacy node auto-start defaults are not treated as an explicit startup opt-in");
featureState.Settings.Nodes.AutoStart = true;
await featureStore.SaveOrThrowAsync();
await featureStore.LoadAsync();
using (var optedInJson = JsonDocument.Parse(File.ReadAllText(featureStore.FileFullName)))
    Check(featureState.Settings.Nodes.AutoStart &&
          optedInJson.RootElement.GetProperty("nodes").GetProperty("startWithNpp").GetBoolean() &&
          !optedInJson.RootElement.GetProperty("nodes").TryGetProperty("autoStart", out _),
        "an explicit start-with-NPP preference is persisted independently of the retired default");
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
var oldLocalhostOverride = new AppSettings();
oldLocalhostOverride.Routing.ProxyHost = "192.0.2.25";
oldLocalhostOverride.Routing.UseLocalhost = true;
oldLocalhostOverride.Normalize();
Check(oldLocalhostOverride.Routing.ProxyHost == "127.0.0.1" && !oldLocalhostOverride.Routing.UseLocalhost,
    "legacy localhost override migrates to its effective address without retaining the address lock");
oldLocalhostOverride.Routing.ProxyHost = "192.0.2.25";
oldLocalhostOverride.Normalize();
using (var migratedAddress = JsonDocument.Parse(JsonSerializer.Serialize(oldLocalhostOverride, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
    Check(oldLocalhostOverride.Routing.ProxyHost == "192.0.2.25" &&
          !migratedAddress.RootElement.GetProperty("routing").TryGetProperty("useLocalhost", out _),
        "custom addresses remain editable after migration and the retired override is no longer saved");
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
var portableLogs = Directory.CreateDirectory(Path.Combine(portable, "logging")).FullName;
var portableLog = Path.Combine(portableLogs, "application20261104.log");
var installedLog = Path.Combine(activeLogs, "application20261104.log");
File.WriteAllText(portableLog, "portable log");
File.WriteAllText(installedLog, "installed log");
var portableData = ApplicationData.Prepare(Path.Combine(portable, "current"), localData);
new SessionLogFiles(portableData).DeletePreviousLogs();
Check(portableData == portable && !File.Exists(Path.Combine(portable, "data", "settings.json")),
    "a portable instance remains isolated from the installed profile");
Check(!File.Exists(portableLog) && File.Exists(installedLog), "portable startup only cleans logs in its own profile");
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
var activeRouter = new ProcessRouter(native);
var addition = Path.Combine(root, "运行中 [2].exe");
await activeRouter.AddExecutablePathsAsync([executable, addition, addition.ToUpperInvariant()]);
Check(api.AppendedPatterns.Single().SequenceEqual([ProcessPathRules.ForExecutable(addition)]),
    "hot additions send only newly selected full paths in a single batch");
await activeRouter.AddExecutablePathsAsync([addition]);
Check(api.AppendedPatterns.Count == 1, "selecting another group with the same executable is idempotent");
await Reject<ArgumentException>(() => activeRouter.AddExecutablePathsAsync([addition, "relative.exe"]),
    "invalid live paths are rejected before touching the active native rules");
var anotherAddition = Path.Combine(root, "another.exe");
api.AppendResult = false;
await Reject<InvalidOperationException>(() => activeRouter.AddExecutablePathsAsync([anotherAddition]),
    "an unsuccessful native update is reported");
api.AppendResult = true;
await activeRouter.AddExecutablePathsAsync([anotherAddition]);
Check(api.AppendedPatterns.Count == 3 && native.IsActive && api.ShutdownCount == 0,
    "a failed addition does not stop routing or prevent retrying the same path");
api.RemoveResult = false;
await Reject<InvalidOperationException>(() => activeRouter.RemoveExecutablePathsAsync([anotherAddition, executable]),
    "an unsuccessful batch removal is reported");
api.RemoveResult = true;
await activeRouter.RemoveExecutablePathsAsync([anotherAddition, executable]);
Check(api.RemovedIndexes.Count == 2 && api.RemovedIndexes.All(indexes => indexes.SequenceEqual(new nuint[] { 0, 2 })),
    "a rejected removal keeps the original index mapping for retry");
await activeRouter.RemoveExecutablePathsAsync([anotherAddition, addition.ToUpperInvariant()]);
await activeRouter.RemoveExecutablePathsAsync([addition]);
Check(api.RemovedIndexes.Count == 3 && api.RemovedIndexes[^1].SequenceEqual(new nuint[] { 0 }) &&
      native.IsActive && api.ShutdownCount == 0,
    "only active paths are removed and removing the last rule leaves the session ready for additions");
await native.StopAsync();
Check(!native.IsActive && api.ShutdownCount == 1, "native shutdown is called once for an active session");
await Reject<InvalidOperationException>(() => activeRouter.AddExecutablePathsAsync([addition]),
    "a stopped session rejects live rule updates");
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
    public Task AddExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken token) => throw new NotSupportedException();
    public Task RemoveExecutablePathsAsync(IReadOnlyList<string> paths, CancellationToken token) => throw new NotSupportedException();
    public TrafficSnapshot ReadTraffic() => default;
}

sealed class FakeApi : IRedirectorApi
{
    public Dictionary<RedirectorOption, string> Values { get; } = [];
    public List<RedirectorOption> Options { get; } = [];
    public bool InitializeResult { get; set; } = true;
    public bool AppendResult { get; set; } = true;
    public bool RemoveResult { get; set; } = true;
    public List<string[]> AppendedPatterns { get; } = [];
    public List<nuint[]> RemovedIndexes { get; } = [];
    public Action? OnInitialize { get; set; }
    public int ShutdownCount { get; private set; }
    public bool Set(RedirectorOption option, string value) { Values[option] = value; Options.Add(option); return true; }
    public bool Initialize() { OnInitialize?.Invoke(); return InitializeResult; }
    public bool AppendRules(string[] patterns)
    {
        AppendedPatterns.Add(patterns);
        return AppendResult;
    }
    public bool RemoveRules(nuint[] indexes)
    {
        RemovedIndexes.Add(indexes);
        return RemoveResult;
    }
    public void Shutdown() => ShutdownCount++;
    public TrafficSnapshot ReadTraffic() => new(10, 20);
}
