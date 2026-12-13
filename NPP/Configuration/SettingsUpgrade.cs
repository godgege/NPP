using System.Text.Json;
using System.Text.Json.Nodes;
using NPP.Models;
using NPP.Routing;
using static NPP.Models.ApplicationSelection;

namespace NPP.Configuration;

// 用户数据升级集中维护在这里。SchemaVersion 表示 JSON 格式，DataVersion 记录已完成的数据转换。
internal sealed class SettingsUpgrade
{
    internal const int CurrentDataVersion = 1;
    private readonly HashSet<string> _pendingGroups = new(StringComparer.OrdinalIgnoreCase);

    // 每次加载（包括从备份恢复）都先在这里解释历史格式。业务逻辑只使用 ApplicationRules。
    internal (AppSettings Settings, bool Imported) Read(string content, JsonSerializerOptions options)
    {
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("Settings must be a JSON object.");
        var imported = !TryProperty(root, "schemaVersion", out var schema);
        if (imported && (TryProperty(root, "routing", out _) || TryProperty(root, "nodes", out _)))
            throw new JsonException("Current settings are missing their schemaVersion marker.");
        if (!imported && (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) ||
            version != AppSettings.CurrentSchemaVersion))
            throw new NotSupportedException("此设置文件的版本不受当前 NPP 支持。");

        var settings = imported ? Import(root)
            : JsonSerializer.Deserialize<AppSettings>(content, options) ?? throw new JsonException("Settings are empty.");
        settings.Routing ??= new();
        ReadLegacyFields(root, settings);
        _pendingGroups.Clear();
        if (imported && TryProperty(root, "LiteProcessGroups", out var flat))
            ReadProcessGroups(settings, flat, flatKeys: true);
        else if (TryProperty(root, "routing", out var routing) && routing.ValueKind == JsonValueKind.Object &&
                 TryProperty(routing, "processGroups", out var groups))
            ReadProcessGroups(settings, groups, flatKeys: false);
        settings.Normalize();
        return (settings, imported);
    }

    private void ReadProcessGroups(AppSettings settings, JsonElement groups, bool flatKeys)
    {
        if (groups.ValueKind != JsonValueKind.Object) return;
        var routing = settings.Routing;
        routing.ApplicationRules ??= new(StringComparer.OrdinalIgnoreCase);
        routing.ManualApplicationTargets ??= new(StringComparer.OrdinalIgnoreCase);
        var currentKeys = routing.ApplicationRules.Keys.Select(AppSettings.NormalizeRuleSource)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manualKeys = routing.ManualApplicationTargets.Keys.Select(AppSettings.NormalizeRuleSource)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var legacy = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in groups.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Array) continue;
            var source = property.Name;
            if (flatKeys && Path.IsPathFullyQualified(source)) source = AppSourcePrefix + source;
            var key = AppSettings.NormalizeRuleSource(source);
            // 同一组出现两种写法时，以明确保存的新规则为准，旧路径不能重新加入。
            if (key == null || currentKeys.Contains(key)) continue;
            if (!legacy.TryGetValue(key, out var files)) legacy[key] = files = [];
            files.AddRange(Strings(property.Value));
        }
        foreach (var (key, paths) in legacy)
        {
            var (kind, _) = GetTargetLocation(key);
            var files = paths.Where(file => Path.IsPathFullyQualified(file) &&
                    file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                .Select(NormalizePath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (kind != ApplicationTargetKind.InstalledApplication && files.Count > 0 && !manualKeys.Contains(key))
                routing.ManualApplicationTargets[key] = kind == ApplicationTargetKind.Directory ? [.. files] : null;
            routing.ApplicationRules[key] = new ApplicationRoutingRule { Executables = files };
            if (settings.DataVersion < 1) _pendingGroups.Add(key);
        }
    }

    internal string Serialize(AppSettings settings, JsonSerializerOptions options)
    {
        // 恢复备份或其他设置先保存时，尚待应用发现的旧组要能在下次启动继续转换。
        if (settings.DataVersion >= 1 || _pendingGroups.Count == 0)
            return JsonSerializer.Serialize(settings, options);
        var document = JsonSerializer.SerializeToNode(settings, options)!;
        var routing = document["routing"]!.AsObject();
        var rules = routing["applicationRules"]!.AsObject();
        var pending = new JsonObject();
        foreach (var key in _pendingGroups)
        {
            if (!settings.Routing.ApplicationRules.TryGetValue(key, out var rule) || rule.Directories.Count > 0)
                continue;
            pending[key] = JsonSerializer.SerializeToNode(rule.Executables);
            rules.Remove(key);
        }
        if (pending.Count > 0) routing["processGroups"] = pending;
        return document.ToJsonString(options);
    }

    // 新增转换时递增 CurrentDataVersion，按版本顺序处理。退役的步骤移除后保留版本号。
    // 每次只修改待保存的副本，所有步骤和版本号一起写入。
    internal void Apply(AppSettings candidate, IReadOnlyList<InstalledApp> apps)
    {
        if (candidate.DataVersion < 1)
            UpgradeDirectoryRules(candidate.Routing, apps);
        candidate.DataVersion = CurrentDataVersion;
    }

    // 已打开的窗口可能持有原设置对象的引用。保存成功后仅发布本次转换涉及的字段。
    internal static void Publish(AppSettings current, AppSettings candidate)
    {
        current.Routing.SelectedApplicationExecutableNames = candidate.Routing.SelectedApplicationExecutableNames;
        current.Routing.ApplicationRules = candidate.Routing.ApplicationRules;
        current.DataVersion = candidate.DataVersion;
    }

    private void UpgradeDirectoryRules(RoutingPreferences routing, IReadOnlyList<InstalledApp> apps)
    {
        var savedRoots = routing.ApplicationDirectories.Select(NormalizePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var discoveredRoots = apps.Select(app => NormalizePath(app.InstallPath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = savedRoots.Where(routing.SelectedApplicationIdentities.ContainsKey)
            .Select(root => (Root: root, App: FindApplicationByIdentity(apps, routing.SelectedApplicationIdentities[root])))
            .Where(match => match.App is { HasDedicatedDirectory: true })
            .ToLookup(match => match.App!, match => match.Root);

        foreach (var match in matches)
        {
            var app = match.Key;
            var discovered = NormalizePath(app.InstallPath);
            foreach (var root in match)
            {
                var key = CreateAppSourceKey(root);
                if (routing.ApplicationRules.ContainsKey(key) && !_pendingGroups.Contains(key)) continue;
                var moved = !discovered.Equals(root, StringComparison.OrdinalIgnoreCase);
                if (moved && (savedRoots.Contains(discovered) || discoveredRoots.Contains(root) || match.Count() != 1))
                    continue;

                // 更新器可能已经删掉旧子目录。先用保存的标识和路径核对，之后再清理失效文件。
                var paths = routing.ApplicationRules.GetValueOrDefault(key)?.Executables ?? [];
                if (paths.Count > 0 && !paths.Any(path => IsWithinInstallPath(root, path))) continue;
                var savedName = routing.SelectedApplicationExecutableNames.GetValueOrDefault(root);
                var expected = GetExpectedExecutableName(root, paths, savedName, GetDeclaredExecutablePath(app));
                if (expected == null && (moved || savedName != null)) continue;
                if (expected != null) routing.SelectedApplicationExecutableNames[root] = expected;
                routing.ApplicationRules[key] = DirectoryRule(root, paths);
            }
        }

        foreach (var (key, fixedFiles) in routing.ManualApplicationTargets)
        {
            if (fixedFiles != null || !_pendingGroups.Contains(key) ||
                !routing.ApplicationRules.TryGetValue(key, out var rule)) continue;
            var (kind, path) = GetTargetLocation(key);
            if (kind == ApplicationTargetKind.Directory)
                routing.ApplicationRules[key] = DirectoryRule(path, rule.Executables);
            else if (routing.ApplicationLaunch.GetValueOrDefault(key)?.RoutingDirectory is { } directory)
                routing.ApplicationRules[key] = DirectoryRule(directory, rule.Executables, path);
        }
    }

    private static bool TryProperty(JsonElement value, string name, out JsonElement result)
    {
        foreach (var property in value.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { result = property.Value; return true; }
        result = default;
        return false;
    }

    private static void ReadLegacyFields(JsonElement root, AppSettings settings)
    {
        // 兼容已用早期开发版完成目录转换的配置，避免再次扩大原先保留的精确清单。
        if (TryProperty(root, "routing", out var routing) && routing.ValueKind == JsonValueKind.Object)
        {
            if (settings.DataVersion == 0 && Boolean(routing, "directoryRulesMigrated", false))
                settings.DataVersion = 1;
            if (Boolean(routing, "useLocalhost", false)) settings.Routing.ProxyHost = "127.0.0.1";
        }

        if (TryProperty(root, "exitWhenRoutingStopped", out var stopped) &&
            stopped.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings.ExitWhenClosed = Boolean(root, "exitWhenClosed", false) || stopped.GetBoolean();
    }

    private static AppSettings Import(JsonElement root)
    {
        var settings = new AppSettings
        {
            RunAtStartup = Boolean(root, "RunAtStartup", true),
            MinimizeWhenStarted = Boolean(root, "MinimizeWhenStarted", false),
            ExitWhenClosed = Boolean(root, "ExitWhenClosed", true),
            Language = Text(root, "Language", "System")
        };
        settings.Routing.AutoStart = Boolean(root, "StartWhenOpened", true);
        settings.Routing.ProxyHost = Boolean(root, "UseLocalhostOverride", true)
            ? "127.0.0.1" : Text(root, "LiteProxyHost", "127.0.0.1");
        settings.Routing.ProxyPort = Text(root, "LiteProxyPort", "10808");
        if (TryProperty(root, "Redirector", out var options) && options.ValueKind == JsonValueKind.Object)
        {
            settings.Routing.Advanced.EnableUdp = Boolean(options, "FilterUDP", true);
            settings.Routing.Advanced.IncludeChildProcesses = Boolean(options, "FilterParent", false);
            settings.Routing.Advanced.BypassLan = Boolean(options, "BypassLan", true);
            settings.Routing.Advanced.DnsServer = Text(options, "DNSHost", "1.1.1.1:53");
        }
        if (TryProperty(root, "SelectedAppPaths", out var directories) && directories.ValueKind == JsonValueKind.Array)
            settings.Routing.ApplicationDirectories = Strings(directories);
        return settings;
    }

    private static List<string> Strings(JsonElement array) => array.EnumerateArray()
        .Where(value => value.ValueKind == JsonValueKind.String).Select(value => value.GetString()!).ToList();
    private static bool Boolean(JsonElement root, string key, bool fallback) => TryProperty(root, key, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : fallback;
    private static string Text(JsonElement root, string key, string fallback) => TryProperty(root, key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
}
