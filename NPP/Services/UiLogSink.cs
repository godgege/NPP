using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace NPP.Services;

public sealed class UiLogSink : ILogEventSink
{
    internal const int DisplayLimit = 300;
    private const int HistoryLimit = 1000;
    private const int PreviewLength = 2048;
    private const string ProcessEventPrefix = "[Redirector][EventHandler]";
    private static readonly Regex ProcessEvent = new(
        @"^\[Redirector\]\[EventHandler\]\[([^\]]+)\]\[(\d+)\](?:\[(\d+)\])?\s*(.*)$",
        RegexOptions.CultureInvariant);
    private static readonly Regex ProxyResult = new(@"^\[(.*?)\]\[(ok|proxyConnect|handshake|targetConnect)\](?:\[(0x[0-9A-F]{2})\])? (.*)$",
        RegexOptions.CultureInvariant);

    private readonly object _gate = new();
    private readonly Queue<UiLogEntry> _history = new(HistoryLimit);
    private readonly Queue<UiLogEntry> _summary = new(HistoryLimit);
    private long _historyVersion;
    private long _summaryVersion;

    public void Emit(LogEvent logEvent)
    {
        logEvent.Properties.TryGetValue("NativeOutput", out var value);
        var nativeOutput = (value as ScalarValue)?.Value as string;
        var processEvent = nativeOutput?.StartsWith(ProcessEventPrefix, StringComparison.Ordinal) == true;
        var important = logEvent.Level >= LogEventLevel.Information;
        if (!processEvent && !important) return;

        var category = logEvent.Properties.TryGetValue("LogCategory", out var topic) && topic is ScalarValue { Value: string name }
            ? name
            : nativeOutput is not null ? "分流组件" : "NPP";
        var raw = nativeOutput ?? logEvent.RenderMessage();
        if (logEvent.Exception is { } exception)
            raw += $" · {exception.GetBaseException().Message}";

        // Bound the memory used by each retained event.
        if (raw.Length > PreviewLength)
            raw = raw[..PreviewLength] + "…";

        var message = raw;
        if (processEvent)
        {
            if (DescribeProcessEvent(raw) is not { } description) return;
            (category, message) = description;
        }
        var entry = new UiLogEntry(logEvent.Timestamp.ToString("HH:mm:ss"), DescribeLevel(logEvent.Level), category,
            message, raw, logEvent.Level >= LogEventLevel.Warning);

        lock (_gate)
        {
            Append(_history, entry);
            _historyVersion++;
            if (important)
            {
                Append(_summary, entry);
                _summaryVersion++;
            }
        }
    }

    internal LogSnapshot? ReadSnapshot(bool includeProcessEvents, bool issuesOnly, long previousVersion, string query)
    {
        long version;
        UiLogEntry[] entries;
        lock (_gate)
        {
            var useHistory = includeProcessEvents && !issuesOnly;
            version = useHistory ? _historyVersion : _summaryVersion;
            if (version == previousVersion)
                return null;

            var buffer = useHistory ? _history : _summary;
            entries = buffer.ToArray();
        }

        // Search the retained history, then give the UI only the latest matching rows.
        var visible = new List<UiLogEntry>(Math.Min(entries.Length, DisplayLimit));
        for (var index = entries.Length - 1; index >= 0 && visible.Count < DisplayLimit; index--)
        {
            var entry = entries[index];
            if (issuesOnly && !entry.IsIssue) continue;
            if (query.Length == 0 ||
                entry.RawMessage.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Level.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Message.Contains(query, StringComparison.OrdinalIgnoreCase))
                visible.Add(entry);
        }
        return new LogSnapshot(version, visible);
    }

    private static void Append(Queue<UiLogEntry> buffer, UiLogEntry entry)
    {
        if (buffer.Count == HistoryLimit)
            buffer.Dequeue();
        buffer.Enqueue(entry);
    }

    private static (string Category, string Message)? DescribeProcessEvent(string raw)
    {
        var match = ProcessEvent.Match(raw);
        if (!match.Success)
            return ("进程事件", raw);

        var kind = match.Groups[1].Value;
        var detail = match.Groups[4].Value;
        var processId = match.Groups[3].Value;
        var connectionId = match.Groups[2].Value;
        var context = $"PID {processId} · 连接 #{connectionId}";

        if (kind is "tcpProxyConnected" or "tcpProxyFailed")
        {
            var result = ProxyResult.Match(detail);
            if (!result.Success) return ("TCP 代理连接", raw);
            var reason = result.Groups[2].Value switch
            {
                "proxyConnect" => "无法连接 SOCKS5 代理",
                "handshake" => "SOCKS5 握手失败",
                "targetConnect" => "SOCKS5 CONNECT 未能建立目标连接",
                _ => "SOCKS5 CONNECT 成功"
            };
            if (result.Groups[3].Success)
                reason = DescribeProxyRejection(result.Groups[3].Value);
            var category = kind == "tcpProxyConnected" ? "TCP 代理已连接" : "TCP 代理失败";
            return (category, $"{ShortProcessName(result.Groups[4].Value)} → {result.Groups[1].Value} · {reason} · {context}");
        }

        // Driver notifications for local sockets and closed endpoints add no routing decision.
        if (kind is not ("tcpConnectRequest" or "udpCreated")) return null;

        var sourceStart = detail.IndexOf("[match ", StringComparison.Ordinal);
        if (sourceStart >= 0 && detail.IndexOf("] ", sourceStart, StringComparison.Ordinal) is var sourceEnd &&
            sourceEnd > sourceStart)
        {
            var source = detail[(sourceStart + 7)..sourceEnd] switch
            {
                "directory" => "目录",
                "inherited" => "子进程继承",
                _ => "精确 EXE"
            };
            var target = sourceStart > 0 ? detail[..sourceStart] : string.Empty;
            return (kind == "udpCreated" ? "UDP 命中规则" : "TCP 命中规则",
                $"{detail[(sourceEnd + 2)..]} · {source} {target} · {context}");
        }

        const string targetTag = "[target ";
        if (detail.StartsWith(targetTag, StringComparison.Ordinal))
        {
            var targetEnd = detail.IndexOf("] ", StringComparison.Ordinal);
            if (targetEnd >= 0)
                return ("TCP 命中规则", $"{ShortProcessName(detail[(targetEnd + 2)..])} → {detail[targetTag.Length..targetEnd]} · {context}");
        }

        if (detail.StartsWith('[') && detail.IndexOf(']') is var tagEnd && tagEnd >= 0)
        {
            var decision = detail[1..tagEnd] switch
            {
                "!checkHandleName" => "未命中规则",
                "checkBypassName" => "绕过分流",
                "!filterTCP" => "TCP 分流关闭",
                "!filterUDP" => "UDP 分流关闭",
                "!IPv4 && !IPv6" => "地址类型不支持",
                _ => "分流事件"
            };
            var process = detail[(tagEnd + 1)..].TrimStart();
            if (process.StartsWith("[sample ", StringComparison.Ordinal) && process.IndexOf(']') is var sampleEnd && sampleEnd >= 0)
                process = process[(sampleEnd + 1)..].TrimStart();
            return (decision, $"{ShortProcessName(process)} · {context}");
        }

        return kind == "udpCreated"
            ? ("UDP 命中规则", $"{ShortProcessName(detail)} · {context}")
            : ("TCP 命中规则", $"{detail} · {context}");
    }

    private static string ShortProcessName(string path) => string.IsNullOrWhiteSpace(path) ? "未知进程" : Path.GetFileName(path.Trim());

    private static string DescribeProxyRejection(string reply)
    {
        var reason = reply switch
        {
            "0x02" => "代理规则禁止连接",
            "0x03" => "目标网络不可达",
            "0x04" => "目标主机不可达",
            "0x05" => "目标端口拒绝连接",
            "0x06" => "连接超时",
            "0x07" => "代理不支持该命令",
            "0x08" => "代理不支持此地址类型",
            _ => "代理报告连接失败"
        };
        return $"{reason}（SOCKS5 {reply}）";
    }

    private static string DescribeLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal or LogEventLevel.Error => "错误",
        LogEventLevel.Warning => "警告",
        LogEventLevel.Information => "信息",
        _ => "调试"
    };
}

public sealed record UiLogEntry(string Time, string Level, string Category, string Message, string RawMessage, bool IsIssue);

internal sealed record LogSnapshot(long Version, IReadOnlyList<UiLogEntry> Entries);
