using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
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

// Keep every simulated application and user-data directory inside test results.
var resultsRoot = Path.GetFullPath(Path.Combine("Tests", "results"));
var scenarioRoot = Path.GetFullPath(Path.Combine(resultsRoot, "NodeChecks-" + Guid.NewGuid().ToString("N")));
if (!scenarioRoot.StartsWith(resultsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("Node checks must stay inside the test result directory.");

var paths = new NodeClientPaths(Path.Combine(scenarioRoot, "application"), Path.Combine(scenarioRoot, "user-data"));
var bundled = Path.Combine(paths.ApplicationDirectory, "clients", "v2rayN");
var runtime = Path.Combine(paths.DataDirectory, "clients", "v2rayN");
var requiredFiles = new[] { "v2rayN.exe", "core.bin" };
var baselineBinary = typeof(Program).Assembly.Location;
var updateBinary = typeof(object).Assembly.Location;
var baselineVersion = ReadVersion(baselineBinary);
var updateVersion = ReadVersion(updateBinary);
Check(updateVersion > baselineVersion, "the update fixture has a newer PE file version");

foreach (var directory in new[] { bundled, runtime })
{
    Directory.CreateDirectory(directory);
    File.Copy(baselineBinary, Path.Combine(directory, "v2rayN.exe"));
    File.WriteAllText(Path.Combine(directory, "core.bin"), "old core");
}
File.WriteAllText(Path.Combine(bundled, "package.json"), JsonSerializer.Serialize(new
{
    version = baselineVersion.ToString(), requiredFiles
}));
File.WriteAllText(Path.Combine(runtime, ".npp-package.json"), JsonSerializer.Serialize(new
{
    version = baselineVersion.ToString(), requiredFiles, files = requiredFiles
}));
Directory.CreateDirectory(Path.Combine(runtime, "guiConfigs"));
File.WriteAllText(Path.Combine(runtime, "guiConfigs", "settings.json"), "saved nodes and subscriptions");
File.WriteAllText(Path.Combine(runtime, "user-notes.txt"), "custom user file");

var zip = MakeArchive(updateBinary, includeCore: true);
using var http = new HttpClient(new ArchiveHandler(zip));
var updates = new V2rayNUpdateService(paths, http);
var release = new V2rayNRelease(updateVersion, new Uri("https://fixture.invalid/client.zip"),
    Convert.ToHexString(SHA256.HashData(zip)));
Check(updates.InstalledVersion == baselineVersion && updates.PendingVersion is null,
    "the module reads only the host-supplied application and user-data paths");

var rejectedHash = false;
try { await updates.DownloadAsync(release with { Sha256 = new string('0', 64) }, CancellationToken.None); }
catch (InvalidDataException) { rejectedHash = true; }
Check(rejectedHash && updates.PendingVersion is null && updates.InstalledVersion == baselineVersion,
    "a bad download hash leaves the installed runtime intact");

await Task.WhenAll(updates.DownloadAsync(release, CancellationToken.None), updates.DownloadAsync(release, CancellationToken.None));
Check(updates.PendingVersion == updateVersion, "concurrent download requests share one valid staged package");
File.Delete(Path.Combine(runtime + ".pending", "core.bin"));
await updates.DownloadAsync(release, CancellationToken.None);
Check(File.Exists(Path.Combine(runtime + ".pending", "core.bin")), "a damaged pending package can be downloaded again");
File.WriteAllText(Path.Combine(runtime + ".pending", ".npp-package.json"), JsonSerializer.Serialize(new
{
    version = updateVersion.ToString(), requiredFiles = new[] { "v2rayN.exe" }, files = requiredFiles
}));
Check(updates.PendingVersion is null && !updates.ApplyPending(CancellationToken.None) && updates.InstalledVersion == baselineVersion,
    "a weakened pending manifest cannot bypass the bundled component requirements");
await updates.DownloadAsync(release, CancellationToken.None);
using (var alreadyCanceled = new CancellationTokenSource())
{
    alreadyCanceled.Cancel();
    var canceled = false;
    try { await updates.DownloadAsync(release, alreadyCanceled.Token); }
    catch (OperationCanceledException) { canceled = true; }
    Check(canceled && updates.PendingVersion == updateVersion, "canceling a download waiter leaves the valid pending package intact");
}
Check(updates.PendingVersion == updateVersion && updates.InstalledVersion == baselineVersion,
    "a verified package is staged without replacing the running version");
Check(!Directory.Exists(Path.Combine(runtime + ".pending", "guiConfigs")),
    "configuration supplied inside an update archive is discarded");
Check(updates.ApplyPending(CancellationToken.None), "a pending update can be applied");
Check(updates.InstalledVersion == updateVersion &&
      File.ReadAllText(Path.Combine(runtime, "core.bin")) == "new core", "the new runtime is recognized independently of bundled resources");
CheckUserData(runtime);

updates.RollBackIncompleteUpdate();
Check(updates.InstalledVersion == baselineVersion &&
      File.ReadAllText(Path.Combine(runtime, "core.bin")) == "old core", "a failed startup restores the previous runtime");
CheckUserData(runtime);

await updates.DownloadAsync(release, CancellationToken.None);
Check(updates.ApplyPending(CancellationToken.None), "an update can be retried after rollback");
updates.CompleteUpdate();
Check(updates.InstalledVersion == updateVersion && !Directory.Exists(runtime + ".rollback"),
    "a completed update retains the new runtime and releases its rollback directory");
CheckUserData(runtime);

var incompleteZip = MakeArchive(updateBinary, includeCore: false);
using var incompleteHttp = new HttpClient(new ArchiveHandler(incompleteZip));
var incompleteUpdates = new V2rayNUpdateService(paths, incompleteHttp);
var rejectedIncomplete = false;
try
{
    await incompleteUpdates.DownloadAsync(release with
    {
        Sha256 = Convert.ToHexString(SHA256.HashData(incompleteZip))
    }, CancellationToken.None);
}
catch (InvalidDataException) { rejectedIncomplete = true; }
Check(rejectedIncomplete && incompleteUpdates.PendingVersion is null && incompleteUpdates.InstalledVersion == updateVersion,
    "a correctly hashed archive with missing components cannot replace the runtime");
Check(ReadVersion(Path.Combine(bundled, "v2rayN.exe")) == baselineVersion &&
      File.ReadAllText(Path.Combine(bundled, "core.bin")) == "old core", "runtime updates never modify bundled application resources");
// First use ships metadata only, with no executable in the application directory.
var firstUsePaths = new NodeClientPaths(Path.Combine(scenarioRoot, "first-use-app"), Path.Combine(scenarioRoot, "first-use-data"));
var firstUseMetadata = Path.Combine(firstUsePaths.ApplicationDirectory, "clients", "v2rayN", "package.json");
Directory.CreateDirectory(Path.GetDirectoryName(firstUseMetadata)!);
File.WriteAllText(firstUseMetadata, JsonSerializer.Serialize(new
{
    version = updateVersion.ToString(), url = release.DownloadUri.ToString(), sha256 = release.Sha256, requiredFiles
}));
var firstUseRuntime = Path.Combine(firstUsePaths.DataDirectory, "clients", "v2rayN");
Directory.CreateDirectory(Path.Combine(firstUseRuntime, "guiConfigs"));
File.WriteAllText(Path.Combine(firstUseRuntime, "guiConfigs", "settings.json"), "saved before installation");
var firstUseHandler = new ArchiveHandler(zip);
using var firstUseHttp = new HttpClient(firstUseHandler);
var firstUse = new V2rayNUpdateService(firstUsePaths, firstUseHttp);
var progressReports = new List<V2rayNDownloadProgress>();
await Task.WhenAll(
    firstUse.EnsureAvailableAsync(CancellationToken.None, new InlineProgress(progressReports.Add)),
    firstUse.EnsureAvailableAsync(CancellationToken.None));
Check(firstUse.InstalledVersion is null && firstUse.PendingVersion == updateVersion && firstUseHandler.Requests == 1,
    "first-use requests share one asynchronous download without requiring bundled executables");
Check(progressReports.Any(report => report.BytesReceived > 0 && report.Percentage == 100) &&
      progressReports.Any(report => report.Message.Contains("解压")),
    "download progress reports received bytes, completion and installation stages");
Check(firstUse.ApplyPending(CancellationToken.None), "a first installation can activate over a data-only directory");
firstUse.CompleteUpdate();
Check(firstUse.InstalledVersion == updateVersion &&
      File.ReadAllText(Path.Combine(firstUseRuntime, "guiConfigs", "settings.json")) == "saved before installation",
    "first installation preserves existing node settings instead of archive defaults");
await firstUse.EnsureAvailableAsync(CancellationToken.None);
Check(firstUseHandler.Requests == 1 && !File.Exists(Path.Combine(Path.GetDirectoryName(firstUseMetadata)!, "v2rayN.exe")),
    "subsequent uses reuse the installed client and never populate the application directory");
File.Delete(Path.Combine(firstUseRuntime, "core.bin"));
File.WriteAllText(Path.Combine(firstUseRuntime, ".npp-package.json"), "invalid package marker");
await firstUse.EnsureAvailableAsync(CancellationToken.None);
Check(firstUse.ApplyPending(CancellationToken.None), "an incomplete installation with a corrupt marker can be repaired");
firstUse.CompleteUpdate();
Check(firstUse.InstalledVersion == updateVersion &&
      File.ReadAllText(Path.Combine(firstUseRuntime, "guiConfigs", "settings.json")) == "saved before installation",
    "repairing a downloaded client preserves existing node data");

var canceledPaths = firstUsePaths with { DataDirectory = Path.Combine(scenarioRoot, "canceled-first-use") };
var canceledInstall = new V2rayNUpdateService(canceledPaths, firstUseHttp);
using (var cancellation = new CancellationTokenSource())
{
    var canceled = false;
    try
    {
        await canceledInstall.EnsureAvailableAsync(cancellation.Token, new InlineProgress(report =>
        {
            if (report.BytesReceived > 0) cancellation.Cancel();
        }));
    }
    catch (OperationCanceledException) { canceled = true; }
    Check(canceled && canceledInstall.InstalledVersion is null && canceledInstall.PendingVersion is null,
        "canceling first-use download leaves no installed or partially staged client");
}
await canceledInstall.EnsureAvailableAsync(CancellationToken.None);
Check(canceledInstall.ApplyPending(CancellationToken.None), "a canceled first installation can be retried without restarting NPP");
canceledInstall.CompleteUpdate();
Check(canceledInstall.InstalledVersion == updateVersion, "first installation into an empty directory needs no rollback directory");

var pinnedPaths = new NodeClientPaths(Path.Combine(scenarioRoot, "pinned-app"), Path.Combine(scenarioRoot, "pinned-data"));
var pinnedMetadata = Path.Combine(pinnedPaths.ApplicationDirectory, "clients", "v2rayN", "package.json");
var pinnedRuntime = Path.Combine(pinnedPaths.DataDirectory, "clients", "v2rayN");
Directory.CreateDirectory(Path.GetDirectoryName(pinnedMetadata)!);
Directory.CreateDirectory(pinnedRuntime);
File.Copy(baselineBinary, Path.Combine(pinnedRuntime, "v2rayN.exe"));
File.WriteAllText(Path.Combine(pinnedRuntime, "core.bin"), "existing core");
void SetPinnedVersion(Version version) => File.WriteAllText(pinnedMetadata, JsonSerializer.Serialize(new
{
    version = version.ToString(), url = release.DownloadUri.ToString(), sha256 = release.Sha256, requiredFiles
}));
SetPinnedVersion(baselineVersion);
var pinnedHandler = new ArchiveHandler(zip);
using var pinnedHttp = new HttpClient(pinnedHandler);
var pinned = new V2rayNUpdateService(pinnedPaths, pinnedHttp);
await pinned.EnsureAvailableAsync(CancellationToken.None);
Check(!pinned.IsDownloadRequired && pinnedHandler.Requests == 0,
    "an unchanged NPP client version does not check or download an upstream release");
SetPinnedVersion(updateVersion);
Check(pinned.IsDownloadRequired, "a newer client version supplied by an NPP release is detected from local metadata");
await pinned.EnsureAvailableAsync(CancellationToken.None);
Check(pinnedHandler.Requests == 1 && pinned.ApplyPending(CancellationToken.None),
    "an NPP release can replace an older client with its exact pinned package");
pinned.CompleteUpdate();
SetPinnedVersion(baselineVersion);
await pinned.EnsureAvailableAsync(CancellationToken.None);
Check(pinned.InstalledVersion == updateVersion && pinnedHandler.Requests == 1,
    "a client upgraded by the user is preserved instead of being downgraded to NPP's bundled baseline");
Console.WriteLine($"{passed} node checks passed. Results: {scenarioRoot}");

void CheckUserData(string directory) => Check(
    File.ReadAllText(Path.Combine(directory, "guiConfigs", "settings.json")) == "saved nodes and subscriptions" &&
    File.ReadAllText(Path.Combine(directory, "user-notes.txt")) == "custom user file",
    "saved nodes, subscriptions, and custom files survive a runtime transition");

static Version ReadVersion(string path)
{
    var info = FileVersionInfo.GetVersionInfo(path);
    return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
}

static byte[] MakeArchive(string executable, bool includeCore)
{
    using var buffer = new MemoryStream();
    using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
    {
        archive.CreateEntryFromFile(executable, "v2rayN.exe", CompressionLevel.Fastest);
        if (includeCore) WriteEntry(archive, "core.bin", "new core");
        WriteEntry(archive, "guiConfigs/settings.json", "archive defaults must not overwrite user data");
    }
    return buffer.ToArray();
}

static void WriteEntry(ZipArchive archive, string name, string content)
{
    using var writer = new StreamWriter(archive.CreateEntry(name).Open());
    writer.Write(content);
}

sealed class ArchiveHandler(byte[] archive) : HttpMessageHandler
{
    public int Requests { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        Requests++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
    }
}

sealed class InlineProgress(Action<V2rayNDownloadProgress> report) : IProgress<V2rayNDownloadProgress>
{
    public void Report(V2rayNDownloadProgress value) => report(value);
}
