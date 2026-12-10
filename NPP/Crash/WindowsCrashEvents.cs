using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Xml.Linq;
using Serilog;

namespace NPP.Crash;

internal static class WindowsCrashEvents
{
    private const string RecentApplicationErrors =
        "*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[timediff(@SystemTime) <= 604800000]]]";
    private static readonly XNamespace EventNamespace = "http://schemas.microsoft.com/win/2004/08/events/event";

    public static void TryImport(CrashLogFiles files, string executable)
    {
        try
        {
            var query = new EventLogQuery("Application", PathType.LogName, RecentApplicationErrors) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            while (true)
            {
                using var entry = reader.ReadEvent();
                if (entry is null)
                    break;
                if (entry.TimeCreated is { } time)
                    ImportEvent(files, executable, time, entry.ToXml());
            }
        }
        catch (Exception exception)
        {
            Log.Debug(exception, "Could not import Windows crash events for NPP");
        }
    }

    internal static void ImportEvent(CrashLogFiles files, string executable, DateTimeOffset time, string xml)
    {
        var data = XDocument.Parse(xml).Root?.Element(EventNamespace + "EventData");
        if (data is null)
            return;
        var fields = data.Elements(EventNamespace + "Data")
            .Where(element => element.Attribute("Name") is not null)
            .ToDictionary(element => element.Attribute("Name")!.Value, element => element.Value);
        if (!string.Equals(fields.GetValueOrDefault("AppPath"), executable, StringComparison.OrdinalIgnoreCase) ||
            !TryParseHex(fields.GetValueOrDefault("ProcessId"), out var processId) ||
            processId is <= 0 or > int.MaxValue ||
            !TryParseHex(fields.GetValueOrDefault("ProcessCreationTime"), out var processStart) ||
            processStart <= 0)
            return;

        files.Write((int)processId, processStart, time, fields.GetValueOrDefault("AppVersion") ?? "Unknown",
            "Windows Application Error (Event 1000)", $"""
            Faulting module: {fields.GetValueOrDefault("ModuleName")}
            Module version: {fields.GetValueOrDefault("ModuleVersion")}
            Exception code: {fields.GetValueOrDefault("ExceptionCode")}
            Fault offset: {fields.GetValueOrDefault("FaultingOffset")}
            Windows report ID: {fields.GetValueOrDefault("IntegratorReportId")}
            """);
    }

    private static bool TryParseHex(string? value, out long result)
    {
        if (value?.StartsWith("0x", StringComparison.OrdinalIgnoreCase) == true)
            value = value[2..];
        return long.TryParse(value, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out result);
    }
}
