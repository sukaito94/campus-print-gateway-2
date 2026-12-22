using System.Diagnostics.Eventing.Reader;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;

namespace CampusPrint.Gatekeeper.Diagnostics.Win32;

internal static class Event307Reader
{
    private const string PrintServiceOperationalLog = "Microsoft-Windows-PrintService/Operational";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static int ReadAndExport(string outputJsonlPath, string? printerFilter, int? sinceMinutes)
    {
        var queryFilter = sinceMinutes.HasValue
            ? $"*[System[(EventID=307) and TimeCreated[timediff(@SystemTime) <= {sinceMinutes.Value * 60000L}]]]"
            : "*[System[(EventID=307)]]";

        var query = new EventLogQuery(PrintServiceOperationalLog, PathType.LogName, queryFilter);
        using var reader = new EventLogReader(query);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputJsonlPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        int count = 0;
        using var writer = new StreamWriter(outputJsonlPath, append: false);
        for (var evt = reader.ReadEvent(); evt is not null; evt = reader.ReadEvent())
        {
            using (evt)
            {
                var xml = evt.ToXml();
                if (!Event307XmlParser.TryParse(xml, out var parsed) || parsed is null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(printerFilter) &&
                    !string.Equals(parsed.PrinterName, printerFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                writer.WriteLine(JsonSerializer.Serialize(parsed, JsonOptions));
                count++;
            }
        }

        Console.WriteLine($"Exported {count} Event 307 record(s) (DocumentName stripped) -> {outputJsonlPath}");
        return count;
    }
}
