using System.Net;
using System.Net.Sockets;
using System.Text;
using NPP.Routing.Connectivity;

namespace NPP.Routing;

public sealed record RoutingRequest(ProxyEndpoint Proxy, IReadOnlyList<string> ExecutablePaths, RoutingOptions Options)
{
    public IReadOnlyList<string> DirectoryPaths { get; init; } = [];
    public IReadOnlyDictionary<string, string> RuleOwners { get; init; } = new Dictionary<string, string>();

    // A trailing separator distinguishes directory keys, including directories named *.exe.
    internal string[] RulePaths() => [.. ExecutablePaths, .. DirectoryPaths.Select(ProcessPathRules.DirectoryKey)];

    public RoutingRequest Normalize()
    {
        if (!ProxyEndpoint.TryCreate(Proxy.Host, Proxy.Port.ToString(), out var endpoint) || endpoint is null)
            throw new ArgumentException("请输入有效的 SOCKS5 地址和端口。");
        var paths = ProcessPathRules.NormalizeExecutables(ExecutablePaths);
        var directories = DirectoryPaths.Select(ProcessPathRules.NormalizeDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (paths.Length == 0 && directories.Length == 0)
            throw new ArgumentException("请至少选择一个可执行程序或目录。");
        if (!DnsEndpoint.TryNormalize(Options.DnsServer, out var dns))
            throw new ArgumentException("DNS 服务器格式无效，请使用 IP:端口。");
        return this with { Proxy = endpoint, ExecutablePaths = paths, DirectoryPaths = directories,
            RuleOwners = new Dictionary<string, string>(RuleOwners, StringComparer.OrdinalIgnoreCase),
            Options = Options with { DnsServer = dns } };
    }
}

public static class DnsEndpoint
{
    public static bool TryNormalize(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        IPEndPoint endpoint;
        if (IPAddress.TryParse(value.Trim(), out var address)) endpoint = new(address, 53);
        else if (!IPEndPoint.TryParse(value.Trim(), out endpoint!)) return false;
        if (endpoint.Port == 0) endpoint.Port = 53;
        if (endpoint.Address.AddressFamily == AddressFamily.InterNetworkV6 && endpoint.Address.ScopeId != 0) return false;
        normalized = endpoint.ToString();
        return true;
    }
}

public static class ProcessPathRules
{
    public static string NormalizeDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            throw new ArgumentException("目录规则必须使用完整路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    public static string DirectoryKey(string path)
    {
        var directory = NormalizeDirectory(path);
        return Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar;
    }

    internal static string NormalizeExecutable(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("分流规则必须使用可执行程序的完整路径。");
        return Path.GetFullPath(path);
    }

    internal static string[] NormalizeExecutables(IEnumerable<string> paths) =>
        paths.Select(NormalizeExecutable).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static string ForExecutable(string path) => "^" + Escape(Path.GetFullPath(path)) + "$";
    public static string ForDirectory(string path) => "^" + Escape(Path.GetFullPath(path).TrimEnd('\\', '/') + Path.DirectorySeparatorChar);

    private static string Escape(string value)
    {
        var builder = new StringBuilder();
        foreach (var character in value)
        {
            if ("\\*+?|{}[]()^$.".Contains(character)) builder.Append('\\');
            builder.Append(character);
        }
        return builder.ToString();
    }
}
