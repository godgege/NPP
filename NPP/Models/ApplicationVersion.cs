using System.Reflection;
using System.Text.RegularExpressions;

namespace NPP.Models;

public sealed record ApplicationVersion(string Version, string? BuildNumber)
{
    public string CompactText => BuildNumber is null ? Version : $"{Version}+{BuildNumber}";

    public static ApplicationVersion FromAssembly(Assembly? assembly)
    {
        var informationalVersion = assembly?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return Parse(!string.IsNullOrWhiteSpace(informationalVersion)
            ? informationalVersion
            : assembly?.GetName().Version?.ToString(3) ?? "未知");
    }

    public static ApplicationVersion Parse(string informationalVersion)
    {
        var parts = informationalVersion.Split('+', 2);
        var build = parts.Length == 2
            ? Regex.Match(parts[1], @"(?:^(?:build\.)?|\.build\.)(?<number>[1-9][0-9]*(?:\.[1-9][0-9]*)?)$")
            : Match.Empty;
        return new ApplicationVersion(parts[0], build.Success ? build.Groups["number"].Value : null);
    }

    public string Format(string? installedVersion = null)
    {
        var version = installedVersion ?? Version;
        return BuildNumber is null ? version : $"{version}（Build {BuildNumber}）";
    }
}
