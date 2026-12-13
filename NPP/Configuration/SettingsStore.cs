using System.Text.Json;
using NPP.Models;
using Serilog;

namespace NPP.Configuration;

public sealed class SettingsStore(ApplicationState state)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SettingsUpgrade _upgrade = new();
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    public string FileFullName => Path.Combine(state.DataDirectory, "data", "settings.json");
    private string BackupPath => FileFullName + ".bak";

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
                    (candidate, imported) = _upgrade.Read(content, JsonOptions);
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
                return;
            }
            if (failure is not null) throw new InvalidDataException("设置及备份均无法读取。原文件已保留，请修复后重试。", failure);
            var defaults = new AppSettings { DataVersion = SettingsUpgrade.CurrentDataVersion };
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

    internal async Task<bool> TryUpgradeAsync(IReadOnlyList<InstalledApp> apps)
    {
        await _gate.WaitAsync();
        try
        {
            if (state.Settings.DataVersion >= SettingsUpgrade.CurrentDataVersion) return true;
            var candidate = JsonSerializer.Deserialize<AppSettings>(
                JsonSerializer.Serialize(state.Settings, JsonOptions), JsonOptions)!;
            candidate.Normalize();
            _upgrade.Apply(candidate, apps);
            await SaveCoreAsync(candidate);
            SettingsUpgrade.Publish(state.Settings, candidate);
            return true;
        }
        catch (Exception exception)
        {
            Log.Error(exception, "设置数据升级失败，本次使用原配置，下次启动重试");
            return false;
        }
        finally { _gate.Release(); }
    }

    private async Task SaveCoreAsync(AppSettings settings, bool keepBackup = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileFullName)!);
        var temporary = FileFullName + ".tmp-" + Guid.NewGuid().ToString("N");
        var payload = _upgrade.Serialize(settings, JsonOptions);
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
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
