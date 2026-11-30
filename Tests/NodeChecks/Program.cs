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
      File.ReadAllText(Path.Combine(runtime, "core.bin")) == "new core" &&
      updates.HasNewerRuntime(baselineVersion.ToString()), "the new runtime is recognized independently of bundled resources");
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
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) });
}
