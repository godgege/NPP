using System.Text.RegularExpressions;
using Serilog;

namespace NPP.Services;

internal sealed class TrafficLog
{
    private const int RepeatWindowMs = 5000;
    private const int RecentTargetLimit = 4096;
    private static readonly Regex Observation = new(
        @"\[Redirector\]\[EventHandler\]\[(tcpAccess|udpAccess|dnsQuery)\]\[\d+\]\[(\d+)\]\[(.*?)\]\[(TCP|HTTP|TLS|UDP|DNS)\]\[([a-zA-Z0-9_.-]*)\] (.*)\z",
        RegexOptions.CultureInvariant);
    private readonly Dictionary<string, long> _recentTargets = new(StringComparer.OrdinalIgnoreCase);

    public bool TryWrite(string line)
    {
        var observation = Observation.Match(line);
        if (!observation.Success) return false;

        var kind = observation.Groups[1].Value;
        var processId = observation.Groups[2].Value;
        var endpoint = observation.Groups[3].Value;
        var protocol = observation.Groups[4].Value;
        var host = observation.Groups[5].Value;
        var path = observation.Groups[6].Value;
        var application = Path.GetFileName(path);
        if (string.IsNullOrWhiteSpace(application)) application = "未知进程";

        var destination = host.Length == 0 ? endpoint : host;
        var key = $"{application}\u001f{processId}\u001f{protocol}\u001f{destination}";
        var now = Environment.TickCount64;
        if (_recentTargets.TryGetValue(key, out var previous) && now - previous < RepeatWindowMs)
            return true;

        if (_recentTargets.Count >= RecentTargetLimit) _recentTargets.Clear();
        _recentTargets[key] = now;

        if (kind == "dnsQuery")
        {
            Log.ForContext("LogCategory", "DNS 查询").Information("{Application} (PID {ProcessId}) 查询 {Domain} · 原目标 {Endpoint}",
                application, processId, destination, endpoint);
        }
        else
        {
            var target = host.Length == 0 ? endpoint : $"{host} ({endpoint})";
            var source = protocol == "TLS" ? "TLS SNI" : protocol;
            Log.ForContext("LogCategory", "代理访问").Information("{Application} (PID {ProcessId}) → {Target} · {Protocol}",
                application, processId, target, source);
        }
        return true;
    }
}
