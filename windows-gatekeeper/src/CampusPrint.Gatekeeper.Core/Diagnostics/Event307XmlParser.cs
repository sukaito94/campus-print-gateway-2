using System.Globalization;
using System.Xml.Linq;

namespace CampusPrint.Gatekeeper.Core.Diagnostics;

/// <summary>
/// Parsed metadata from Windows Microsoft-Windows-PrintService/Operational Event ID 307.
/// Privacy boundary: DocumentName (Param2) is deliberately NOT read, stored, or serialized.
/// </summary>
public sealed record Event307Record(
    long EventRecordId,
    DateTimeOffset TimeCreatedUtc,
    int WindowsJobId,
    string PrinterName,
    string PortName,
    long? SizeBytes,
    int? PagesPrinted);

public static class Event307XmlParser
{
    public static bool TryParse(string eventXml, out Event307Record? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(eventXml))
        {
            return false;
        }

        XDocument doc;
        try
        {
            doc = XDocument.Parse(eventXml);
        }
        catch
        {
            return false;
        }

        var root = doc.Root;
        if (root is null)
        {
            return false;
        }

        var system = root.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
        if (system is null)
        {
            return false;
        }

        var eventIdStr = system.Elements().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value;
        if (!int.TryParse(eventIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId) ||
            eventId != 307)
        {
            return false;
        }

        var timeCreatedAttr = system.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "TimeCreated")
            ?.Attribute("SystemTime")?.Value;
        if (!DateTimeOffset.TryParse(
                timeCreatedAttr,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timeCreatedUtc))
        {
            return false;
        }

        var recordIdStr = system.Elements().FirstOrDefault(e => e.Name.LocalName == "EventRecordID")?.Value;
        long.TryParse(recordIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventRecordId);

        var userData = root.Elements().FirstOrDefault(e => e.Name.LocalName == "UserData");
        var docPrinted = userData?.Elements().FirstOrDefault(e => e.Name.LocalName == "DocumentPrinted");
        if (docPrinted is null)
        {
            return false;
        }

        string GetParam(string name) =>
            docPrinted.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value?.Trim() ?? string.Empty;

        // Param1 = JobId
        // Param2 = DocumentName (DELIBERATELY IGNORED — never extracted or logged)
        // Param3 = UserName (not needed for accounting diagnostics)
        // Param4 = MachineName (not needed)
        // Param5 = PrinterName
        // Param6 = PortName
        // Param7 = Size in bytes
        // Param8 = PagesPrinted
        if (!int.TryParse(GetParam("Param1"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var jobId))
        {
            return false;
        }

        var printerName = GetParam("Param5");
        var portName = GetParam("Param6");

        long? sizeBytes = long.TryParse(GetParam("Param7"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sz)
            ? sz
            : null;

        int? pagesPrinted = int.TryParse(GetParam("Param8"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pg)
            ? pg
            : null;

        record = new Event307Record(
            EventRecordId: eventRecordId,
            TimeCreatedUtc: timeCreatedUtc,
            WindowsJobId: jobId,
            PrinterName: printerName,
            PortName: portName,
            SizeBytes: sizeBytes,
            PagesPrinted: pagesPrinted);

        return true;
    }
}
