using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

namespace Netch.App.Services;

public sealed class UiLogSink : ILogEventSink
{
    internal const int DisplayLimit = 300;
    private const int HistoryLimit = 1000;
    private const int PreviewLength = 2048;
    private const string ProcessEventPrefix = "[Redirector][EventHandler]";
    private static readonly Regex ProcessEvent = new(
        @"^\[Redirector\]\[EventHandler\]\[([^\]]+)\]\[(\d+)\](?:\[(\d+)\])?\s*(.*)$",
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
        var raw = nativeOutput ?? logEvent.RenderMessage();
        // The file sink keeps the complete event. Keep large messages cheap to display here.
        if (raw.Length > PreviewLength)
            raw = raw[..PreviewLength] + "…";

        var processEvent = raw.StartsWith(ProcessEventPrefix, StringComparison.Ordinal);
        var nativeIssue = nativeOutput is not null && !processEvent &&
            (raw.Contains("failed", StringComparison.OrdinalIgnoreCase) ||
             raw.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
             raw.Contains("error", StringComparison.OrdinalIgnoreCase));
        var (category, message) = processEvent
            ? DescribeProcessEvent(raw)
            : (nativeIssue ? "代理异常" : DescribeLevel(logEvent.Level), raw);
        var entry = new UiLogEntry(logEvent.Timestamp.ToString("HH:mm:ss"), category, message, raw);

        lock (_gate)
        {
            Append(_history, entry);
            _historyVersion++;
            if (logEvent.Level >= LogEventLevel.Information || nativeIssue)
            {
                Append(_summary, entry);
                _summaryVersion++;
            }
        }
    }

    internal LogSnapshot? ReadSnapshot(bool includeProcessEvents, long previousVersion, string query)
    {
        long version;
        UiLogEntry[] entries;
        lock (_gate)
        {
            version = includeProcessEvents ? _historyVersion : _summaryVersion;
            if (version == previousVersion)
                return null;

            var buffer = includeProcessEvents ? _history : _summary;
            entries = buffer.ToArray();
        }

        // Search the retained history, then give the UI only the latest matching rows.
        var visible = new List<UiLogEntry>(Math.Min(entries.Length, DisplayLimit));
        for (var index = entries.Length - 1; index >= 0 && visible.Count < DisplayLimit; index--)
        {
            var entry = entries[index];
            if (query.Length == 0 ||
                entry.RawMessage.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                entry.Category.Contains(query, StringComparison.OrdinalIgnoreCase) ||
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

    private static (string Category, string Message) DescribeProcessEvent(string raw)
    {
        var match = ProcessEvent.Match(raw);
        if (!match.Success)
            return ("进程事件", raw);

        var category = match.Groups[1].Value switch
        {
            "tcpConnectRequest" => "TCP 请求",
            "tcpConnected" => "TCP 连接",
            "udpCreated" => "UDP 打开",
            "udpClosed" => "UDP 关闭",
            _ => "进程事件"
        };
        var detail = match.Groups[4].Value;
        if (detail.StartsWith("[!checkHandleName]", StringComparison.Ordinal))
        {
            category = "未命中分流";
            detail = detail["[!checkHandleName]".Length..].TrimStart();
        }
        else if (detail.StartsWith("[checkBypassName]", StringComparison.Ordinal))
        {
            category = "绕过分流";
            detail = detail["[checkBypassName]".Length..].TrimStart();
        }

        // Keep the executable name visible in the table and the full path in RawMessage.
        var driveSeparator = detail.IndexOf(":\\", StringComparison.Ordinal);
        if (driveSeparator > 0 && char.IsAsciiLetter(detail[driveSeparator - 1]) &&
            detail.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            detail = detail[..(driveSeparator - 1)] + detail[(detail.LastIndexOf('\\') + 1)..];

        var connectionId = match.Groups[2].Value;
        if (!match.Groups[3].Success)
            return (category, $"连接 #{connectionId} {detail}".TrimEnd());

        var processId = match.Groups[3].Value;
        return (category, $"PID {processId} · 连接 #{connectionId} {detail}".TrimEnd());
    }

    private static string DescribeLevel(LogEventLevel level) => level switch
    {
        LogEventLevel.Fatal or LogEventLevel.Error => "错误",
        LogEventLevel.Warning => "警告",
        LogEventLevel.Information => "信息",
        _ => "调试"
    };
}

public sealed record UiLogEntry(string Time, string Category, string Message, string RawMessage);

internal sealed record LogSnapshot(long Version, IReadOnlyList<UiLogEntry> Entries);
