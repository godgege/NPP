using System.Text.Json;
using NPP.Models;
using Serilog;

namespace NPP.Configuration;

public sealed class SettingsStore(ApplicationState state)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string FileFullName => Path.Combine(state.DataDirectory, "data", "settings.json");
    private string BackupPath => FileFullName + ".bak";
    public bool PersistedRunAtStartup { get; private set; }

    public async Task LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            Exception? failure = null;
            foreach (var path in new[] { FileFullName, BackupPath })
            {
                if (!File.Exists(path)) continue;
                string content;
                bool imported;
                AppSettings candidate;
                try
                {
                    content = await File.ReadAllTextAsync(path);
                    using var document = JsonDocument.Parse(content);
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Settings must be a JSON object.");
                    imported = !SettingsUpgrade.TryProperty(root, "schemaVersion", out var schema);
                    if (imported && (SettingsUpgrade.TryProperty(root, "routing", out _) || SettingsUpgrade.TryProperty(root, "nodes", out _)))
                        throw new JsonException("Current settings are missing their schemaVersion marker.");
                    if (!imported && (schema.ValueKind != JsonValueKind.Number ||
                        !schema.TryGetInt32(out var schemaVersion) || schemaVersion != AppSettings.CurrentSchemaVersion))
                        throw new NotSupportedException("此设置文件的版本不受当前 NPP 支持。");
                    candidate = imported ? SettingsUpgrade.Import(root)
                        : JsonSerializer.Deserialize<AppSettings>(content, JsonOptions) ?? throw new JsonException("Settings are empty.");
                    SettingsUpgrade.MergeLegacyClosePreferences(root, candidate);
                    candidate.Normalize();
                }
                catch (Exception exception) when (exception is JsonException or IOException)
                {
                    failure = exception;
                    Log.Warning(exception, "Unable to read settings from {Path}", path);
                    continue;
                }

                // A write failure must not be mistaken for an unreadable primary
                // and must never switch the application to a stale backup.
                if (imported)
                {
                    var original = Path.Combine(Path.GetDirectoryName(FileFullName)!, "settings.pre-v1.json");
                    if (!File.Exists(original)) await File.WriteAllTextAsync(original, content);
                }
                if (imported || path != FileFullName) await SaveCoreAsync(candidate, keepBackup: path == BackupPath);
                state.Settings = candidate;
                PersistedRunAtStartup = candidate.RunAtStartup;
                return;
            }
            if (failure is not null) throw new InvalidDataException("设置及备份均无法读取。原文件已保留，请修复后重试。", failure);
            var defaults = new AppSettings();
            await SaveCoreAsync(defaults);
            state.Settings = defaults;
        }
        finally { _gate.Release(); }
    }

    public async Task SaveAsync()
    {
        try { await SaveOrThrowAsync(); }
        catch (Exception exception) { Log.Error(exception, "Unable to save application settings"); }
    }

    public async Task SaveOrThrowAsync()
    {
        await _gate.WaitAsync();
        try { await SaveCoreAsync(state.Settings); }
        finally { _gate.Release(); }
    }

    private async Task SaveCoreAsync(AppSettings settings, bool keepBackup = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileFullName)!);
        var temporary = FileFullName + ".tmp-" + Guid.NewGuid().ToString("N");
        var payload = JsonSerializer.Serialize(settings, JsonOptions);
        using var snapshot = JsonDocument.Parse(payload);
        var persistedStartup = snapshot.RootElement.GetProperty("runAtStartup").GetBoolean();
        try
        {
            await File.WriteAllTextAsync(temporary, payload);
            if (File.Exists(FileFullName) && keepBackup)
            {
                File.Copy(FileFullName, FileFullName + ".unreadable-" + Guid.NewGuid().ToString("N"));
                File.Move(temporary, FileFullName, overwrite: true);
            }
            else if (File.Exists(FileFullName)) File.Replace(temporary, FileFullName, BackupPath);
            else File.Move(temporary, FileFullName);
            PersistedRunAtStartup = persistedStartup;
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
