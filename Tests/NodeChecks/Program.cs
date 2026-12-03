using System.Diagnostics;
using System.Text.Json;
using NPP.Nodes;
using NPP.Nodes.V2rayN;

var passed = 0;
void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
    Console.WriteLine($"PASS: {message}");
    passed++;
}

// Keep all simulated installations and profiles inside test results.
var resultsRoot = Path.GetFullPath(Path.Combine("Tests", "results"));
var scenarioRoot = Path.GetFullPath(Path.Combine(resultsRoot, "NodeChecks-" + Guid.NewGuid().ToString("N")));
if (!scenarioRoot.StartsWith(resultsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Node checks must stay inside the test result directory.");

const string executableName = "v2rayN.exe";
var coreName = Path.Combine("bin", "core.bin");
var requiredFiles = new[] { executableName, coreName };
var baselineBinary = typeof(Program).Assembly.Location;
var updateBinary = typeof(object).Assembly.Location;
var baselineVersion = ReadVersion(baselineBinary);
var updateVersion = ReadVersion(updateBinary);
Check(updateVersion > baselineVersion, "the update fixture has a newer PE file version");

var paths = new NodeClientPaths(Path.Combine(scenarioRoot, "application"), Path.Combine(scenarioRoot, "user-data"));
var bundled = ClientDirectory(paths.ApplicationDirectory);
var runtime = ClientDirectory(paths.DataDirectory);
WriteClient(bundled, updateBinary, "new core");
WriteMetadata(bundled, updateVersion);
WriteConfig(bundled, "bundle defaults must not overwrite user data");
WriteClient(runtime, baselineBinary, "old core");
File.WriteAllText(Path.Combine(runtime, ".npp-package.json"), JsonSerializer.Serialize(new
{
    version = baselineVersion.ToString(), requiredFiles, files = requiredFiles
}));
WriteConfig(runtime, "saved nodes and subscriptions");
File.WriteAllText(Path.Combine(runtime, "user-notes.txt"), "custom user file");

var updates = new V2rayNUpdateService(paths);
Check(updates.InstalledVersion == baselineVersion,
    "the module discovers the installed client and expanded bundle from host-supplied paths");

File.Delete(Path.Combine(bundled, coreName));
Check(await RejectInvalidBundleAsync(updates) && updates.InstalledVersion == baselineVersion,
    "an incomplete local bundle cannot replace an installed runtime");
File.WriteAllText(Path.Combine(bundled, coreName), "new core");
File.WriteAllText(Path.Combine(bundled, executableName), "corrupt executable");
Check(await RejectInvalidBundleAsync(updates) && updates.InstalledVersion == baselineVersion,
    "a corrupted bundled executable cannot replace an installed runtime");
File.Copy(baselineBinary, Path.Combine(bundled, executableName), overwrite: true);
Check(await RejectInvalidBundleAsync(updates) && updates.InstalledVersion == baselineVersion,
    "a local bundle with an unexpected executable version cannot replace an installed runtime");
File.Copy(updateBinary, Path.Combine(bundled, executableName), overwrite: true);

var concurrent = await Task.WhenAll(updates.EnsureAvailableAsync(CancellationToken.None),
    updates.EnsureAvailableAsync(CancellationToken.None));
Check(concurrent.Count(replaced => replaced) == 1 && updates.InstalledVersion == updateVersion,
    "concurrent availability requests install the bundled update once");

using var canceled = new CancellationTokenSource();
canceled.Cancel();
Check(await IsCanceledAsync(updates, canceled.Token) && updates.InstalledVersion == updateVersion,
    "canceling an availability request preserves the newly installed client");
Check(updates.InstalledVersion == updateVersion && File.ReadAllText(Path.Combine(runtime, coreName)) == "new core",
    "installing the bundle replaces the runtime binaries");
CheckUserData(runtime);

updates.RollBackIncompleteUpdate();
Check(updates.InstalledVersion == baselineVersion && File.ReadAllText(Path.Combine(runtime, coreName)) == "old core",
    "a failed startup restores the previous runtime");
CheckUserData(runtime);

Check(await updates.EnsureAvailableAsync(CancellationToken.None), "a bundled update can be retried after rollback");
File.Delete(Path.Combine(bundled, coreName));
var restarted = new V2rayNUpdateService(paths);
Check(await RejectInvalidBundleAsync(restarted) && restarted.InstalledVersion == baselineVersion &&
      File.ReadAllText(Path.Combine(runtime, coreName)) == "old core",
    "reopening after an uncompleted update restores the previous runtime before validating the bundle");
CheckUserData(runtime);
File.WriteAllText(Path.Combine(bundled, coreName), "new core");
Check(await restarted.EnsureAvailableAsync(CancellationToken.None), "the bundled update can be installed again after recovery");
restarted.CompleteUpdate();
Check(restarted.InstalledVersion == updateVersion && !Directory.Exists(runtime + ".rollback"),
    "a completed update retains the new runtime and releases the rollback directory");
CheckUserData(runtime);
Check(ReadVersion(Path.Combine(bundled, executableName)) == updateVersion &&
      File.ReadAllText(Path.Combine(bundled, coreName)) == "new core" &&
      ReadConfig(bundled) == "bundle defaults must not overwrite user data",
    "runtime staging and installation leave bundled application resources intact");

var firstUsePaths = new NodeClientPaths(Path.Combine(scenarioRoot, "first-use-app"), Path.Combine(scenarioRoot, "first-use-data"));
var firstUseBundle = ClientDirectory(firstUsePaths.ApplicationDirectory);
var firstUseRuntime = ClientDirectory(firstUsePaths.DataDirectory);
WriteMetadata(firstUseBundle, updateVersion);
WriteConfig(firstUseRuntime, "saved before installation");
var firstUse = new V2rayNUpdateService(firstUsePaths);
Check(await RejectInvalidBundleAsync(firstUse) && firstUse.InstalledVersion is null,
    "metadata alone cannot install a client for first use");
WriteClient(firstUseBundle, updateBinary, "bundled core");
WriteConfig(firstUseBundle, "bundle defaults must not overwrite user data");
Check(await firstUse.EnsureAvailableAsync(CancellationToken.None) && firstUse.InstalledVersion == updateVersion,
    "first use installs the expanded local bundle offline over a data-only directory");
firstUse.CompleteUpdate();
Check(firstUse.InstalledVersion == updateVersion && ReadConfig(firstUseRuntime) == "saved before installation",
    "first installation preserves preexisting node settings");
File.Delete(Path.Combine(firstUseRuntime, coreName));
File.WriteAllText(Path.Combine(firstUseRuntime, ".npp-package.json"), "invalid package marker");
Check(await firstUse.EnsureAvailableAsync(CancellationToken.None),
    "the bundle repairs an incomplete installation with a corrupt marker");
firstUse.CompleteUpdate();
Check(firstUse.InstalledVersion == updateVersion && ReadConfig(firstUseRuntime) == "saved before installation",
    "repairing an installed client preserves existing node data");

var canceledPaths = firstUsePaths with { DataDirectory = Path.Combine(scenarioRoot, "canceled-first-use") };
var canceledInstall = new V2rayNUpdateService(canceledPaths);
Check(await IsCanceledAsync(canceledInstall, canceled.Token) &&
      canceledInstall.InstalledVersion is null && !Directory.Exists(ClientDirectory(canceledPaths.DataDirectory)),
    "canceling first use leaves the runtime absent");
Check(await canceledInstall.EnsureAvailableAsync(CancellationToken.None), "a canceled first installation can be retried");
canceledInstall.CompleteUpdate();
Check(canceledInstall.InstalledVersion == updateVersion, "first installation into an empty profile completes offline");
Check(!Directory.Exists(Path.Combine(ClientDirectory(canceledPaths.DataDirectory), "guiConfigs")),
    "first installation excludes configuration bundled with the client");

var pinnedPaths = new NodeClientPaths(Path.Combine(scenarioRoot, "pinned-app"), Path.Combine(scenarioRoot, "pinned-data"));
var pinnedBundle = ClientDirectory(pinnedPaths.ApplicationDirectory);
var pinnedRuntime = ClientDirectory(pinnedPaths.DataDirectory);
WriteClient(pinnedRuntime, baselineBinary, "existing core");
WriteMetadata(pinnedBundle, baselineVersion);
var pinned = new V2rayNUpdateService(pinnedPaths);
Check(!(await pinned.EnsureAvailableAsync(CancellationToken.None)) && pinned.InstalledVersion == baselineVersion &&
      !File.Exists(Path.Combine(pinnedBundle, executableName)),
    "an equal and complete installed client is reused without opening a bundle executable");

WriteMetadata(pinnedBundle, updateVersion);
Check(await RejectInvalidBundleAsync(pinned) && pinned.InstalledVersion == baselineVersion,
    "a changed pinned version requires matching expanded assets before an update is installed");
WriteClient(pinnedBundle, updateBinary, "pinned core");
Check(await pinned.EnsureAvailableAsync(CancellationToken.None), "the expanded bundle can install a newly pinned version");
pinned.CompleteUpdate();
WriteMetadata(pinnedBundle, baselineVersion);
File.Delete(Path.Combine(pinnedBundle, executableName));
Check(!(await pinned.EnsureAvailableAsync(CancellationToken.None)) && pinned.InstalledVersion == updateVersion &&
      File.ReadAllText(Path.Combine(pinnedRuntime, coreName)) == "pinned core",
    "a newer complete installed client is preserved without needing the baseline bundle executable");

Console.WriteLine($"{passed} node checks passed. Results: {scenarioRoot}");

void WriteClient(string directory, string binary, string coreContents)
{
    Directory.CreateDirectory(directory);
    File.Copy(binary, Path.Combine(directory, executableName), overwrite: true);
    var core = Path.Combine(directory, coreName);
    Directory.CreateDirectory(Path.GetDirectoryName(core)!);
    File.WriteAllText(core, coreContents);
}

void WriteMetadata(string directory, Version version)
{
    Directory.CreateDirectory(directory);
    File.WriteAllText(Path.Combine(directory, "package.json"), JsonSerializer.Serialize(new
    {
        version = version.ToString(), requiredFiles
    }));
}

void CheckUserData(string directory) => Check(
    ReadConfig(directory) == "saved nodes and subscriptions" &&
    File.ReadAllText(Path.Combine(directory, "user-notes.txt")) == "custom user file",
    "saved nodes, subscriptions, and custom files survive a runtime transition");

static string ClientDirectory(string parent) => Path.Combine(parent, "clients", "v2rayN");

static void WriteConfig(string directory, string content)
{
    var config = Path.Combine(directory, "guiConfigs", "settings.json");
    Directory.CreateDirectory(Path.GetDirectoryName(config)!);
    File.WriteAllText(config, content);
}

static string ReadConfig(string directory) => File.ReadAllText(Path.Combine(directory, "guiConfigs", "settings.json"));

static Version ReadVersion(string path)
{
    var info = FileVersionInfo.GetVersionInfo(path);
    return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
}

static async Task<bool> RejectInvalidBundleAsync(V2rayNUpdateService service)
{
    try { await service.EnsureAvailableAsync(CancellationToken.None); }
    catch (InvalidDataException) { return true; }
    return false;
}

static async Task<bool> IsCanceledAsync(V2rayNUpdateService service, CancellationToken token)
{
    try { await service.EnsureAvailableAsync(token); }
    catch (OperationCanceledException) { return true; }
    return false;
}
