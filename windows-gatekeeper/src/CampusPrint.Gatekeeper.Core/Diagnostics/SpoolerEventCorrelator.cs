using System.Globalization;
using System.Text;

namespace CampusPrint.Gatekeeper.Core.Diagnostics;

/// <summary>
/// Raw sample emitted by SpoolerWatcher. Deliberately excludes pDocument.
/// </summary>
public sealed record SpoolerSampleRecord(
    DateTimeOffset ObservedAtUtc,
    string PrinterName,
    int WindowsJobId,
    int? TotalPages,
    int? PagesPrinted,
    uint? DmFields,
    short? DmCopies,
    short? DmDuplex,
    short? DmColor,
    short? DmPaperSize,
    short? DmCollate,
    uint StatusFlags,
    string StatusText,
    string EventReason);

/// <summary>
/// Side-by-side comparison of raw Spooler API observations and Event 307 records.
/// Intentionally does NOT compute TotalPages * dmCopies or assume billable units.
/// </summary>
public sealed record CorrelatedJobRow(
    string PrinterName,
    int WindowsJobId,
    DateTimeOffset? SpoolerFirstSeenUtc,
    DateTimeOffset? SpoolerLastSeenUtc,
    int? SpoolerTotalPagesRaw,
    int? SpoolerPagesPrintedRaw,
    short? SpoolerDmCopiesRaw,
    short? SpoolerDmDuplexRaw,
    short? SpoolerDmColorRaw,
    string? SpoolerStatusFlags,
    string? SpoolerStatusText,
    long? Event307RecordId,
    DateTimeOffset? Event307TimeUtc,
    int? Event307PagesRaw,
    long? Event307BytesRaw);

public static class SpoolerEventCorrelator
{
    public static IReadOnlyList<CorrelatedJobRow> Correlate(
        IReadOnlyList<SpoolerSampleRecord> spoolerSamples,
        IReadOnlyList<Event307Record> event307Records,
        TimeSpan? maxMatchWindow = null)
    {
        var window = maxMatchWindow ?? TimeSpan.FromMinutes(15);

        // Segment spooler samples into job instances by (PrinterName, WindowsJobId) with 30-min gap split
        // to tolerate Windows job ID wraparound across reboots.
        var jobSegments = new List<(string Printer, int JobId, List<SpoolerSampleRecord> Samples)>();
        foreach (var group in spoolerSamples
                     .OrderBy(s => s.ObservedAtUtc)
                     .GroupBy(s => (s.PrinterName, s.WindowsJobId)))
        {
            List<SpoolerSampleRecord>? current = null;
            DateTimeOffset? prevTime = null;
            foreach (var sample in group)
            {
                if (current is null || (prevTime.HasValue && sample.ObservedAtUtc - prevTime.Value > TimeSpan.FromMinutes(30)))
                {
                    current = [];
                    jobSegments.Add((group.Key.PrinterName, group.Key.WindowsJobId, current));
                }

                current.Add(sample);
                prevTime = sample.ObservedAtUtc;
            }
        }

        var availableEvents = event307Records
            .OrderBy(e => e.TimeCreatedUtc)
            .Select((e, idx) => (Index: idx, Record: e))
            .ToList();
        var usedEventIndices = new HashSet<int>();
        var rows = new List<CorrelatedJobRow>();

        foreach (var (printer, jobId, samples) in jobSegments.OrderBy(g => g.Samples[0].ObservedAtUtc))
        {
            var firstSeen = samples[0].ObservedAtUtc;
            var lastSeen = samples[^1].ObservedAtUtc;

            // Choose the highest observed positive raw values or last non-null observation without multiplying.
            int? maxTotalPages = samples.Where(s => s.TotalPages.HasValue).Select(s => s.TotalPages!.Value).DefaultIfEmpty().Max();
            if (!samples.Any(s => s.TotalPages.HasValue)) maxTotalPages = null;

            int? maxPagesPrinted = samples.Where(s => s.PagesPrinted.HasValue).Select(s => s.PagesPrinted!.Value).DefaultIfEmpty().Max();
            if (!samples.Any(s => s.PagesPrinted.HasValue)) maxPagesPrinted = null;

            short? lastDmCopies = samples.LastOrDefault(s => s.DmCopies.HasValue)?.DmCopies;
            short? lastDmDuplex = samples.LastOrDefault(s => s.DmDuplex.HasValue)?.DmDuplex;
            short? lastDmColor = samples.LastOrDefault(s => s.DmColor.HasValue)?.DmColor;
            var lastSample = samples[^1];

            // Match closest unused Event 307 for same printer & jobId within window.
            (int Index, Event307Record Record)? bestMatch = null;
            TimeSpan bestDelta = TimeSpan.MaxValue;
            foreach (var candidate in availableEvents)
            {
                if (usedEventIndices.Contains(candidate.Index)) continue;
                if (!string.Equals(candidate.Record.PrinterName, printer, StringComparison.OrdinalIgnoreCase)) continue;
                if (candidate.Record.WindowsJobId != jobId) continue;

                var delta = candidate.Record.TimeCreatedUtc >= firstSeen
                    ? (candidate.Record.TimeCreatedUtc <= lastSeen
                        ? TimeSpan.Zero
                        : candidate.Record.TimeCreatedUtc - lastSeen)
                    : firstSeen - candidate.Record.TimeCreatedUtc;

                if (delta <= window && delta < bestDelta)
                {
                    bestDelta = delta;
                    bestMatch = candidate;
                }
            }

            if (bestMatch.HasValue)
            {
                usedEventIndices.Add(bestMatch.Value.Index);
            }

            var ev = bestMatch?.Record;
            rows.Add(new CorrelatedJobRow(
                PrinterName: printer,
                WindowsJobId: jobId,
                SpoolerFirstSeenUtc: firstSeen,
                SpoolerLastSeenUtc: lastSeen,
                SpoolerTotalPagesRaw: maxTotalPages,
                SpoolerPagesPrintedRaw: maxPagesPrinted,
                SpoolerDmCopiesRaw: lastDmCopies,
                SpoolerDmDuplexRaw: lastDmDuplex,
                SpoolerDmColorRaw: lastDmColor,
                SpoolerStatusFlags: $"0x{lastSample.StatusFlags:X8}",
                SpoolerStatusText: lastSample.StatusText,
                Event307RecordId: ev?.EventRecordId,
                Event307TimeUtc: ev?.TimeCreatedUtc,
                Event307PagesRaw: ev?.PagesPrinted,
                Event307BytesRaw: ev?.SizeBytes));
        }

        // Also emit unmatched Event 307 records so missing spooler captures are visible in field data.
        foreach (var candidate in availableEvents)
        {
            if (usedEventIndices.Contains(candidate.Index)) continue;
            var ev = candidate.Record;
            rows.Add(new CorrelatedJobRow(
                PrinterName: ev.PrinterName,
                WindowsJobId: ev.WindowsJobId,
                SpoolerFirstSeenUtc: null,
                SpoolerLastSeenUtc: null,
                SpoolerTotalPagesRaw: null,
                SpoolerPagesPrintedRaw: null,
                SpoolerDmCopiesRaw: null,
                SpoolerDmDuplexRaw: null,
                SpoolerDmColorRaw: null,
                SpoolerStatusFlags: null,
                SpoolerStatusText: null,
                Event307RecordId: ev.EventRecordId,
                Event307TimeUtc: ev.TimeCreatedUtc,
                Event307PagesRaw: ev.PagesPrinted,
                Event307BytesRaw: ev.SizeBytes));
        }

        return rows;
    }

    public static void WriteCorrelationCsv(IEnumerable<CorrelatedJobRow> rows, TextWriter writer)
    {
        writer.WriteLine(
            "printer_name,windows_job_id,spooler_first_seen_utc,spooler_last_seen_utc," +
            "spooler_total_pages_raw,spooler_pages_printed_raw,spooler_dm_copies_raw," +
            "spooler_dm_duplex_raw,spooler_dm_color_raw,spooler_status_flags,spooler_status_text," +
            "event307_record_id,event307_time_utc,event307_pages_raw,event307_bytes_raw," +
            "physical_sheets_observed_by_tester,notes");

        foreach (var r in rows)
        {
            var fields = new[]
            {
                CsvEscape(r.PrinterName),
                r.WindowsJobId.ToString(CultureInfo.InvariantCulture),
                CsvEscape(r.SpoolerFirstSeenUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                CsvEscape(r.SpoolerLastSeenUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                r.SpoolerTotalPagesRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.SpoolerPagesPrintedRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.SpoolerDmCopiesRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.SpoolerDmDuplexRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.SpoolerDmColorRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                CsvEscape(r.SpoolerStatusFlags),
                CsvEscape(r.SpoolerStatusText),
                r.Event307RecordId?.ToString(CultureInfo.InvariantCulture) ?? "",
                CsvEscape(r.Event307TimeUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
                r.Event307PagesRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                r.Event307BytesRaw?.ToString(CultureInfo.InvariantCulture) ?? "",
                "", // physical_sheets_observed_by_tester (filled manually on site; never assumed)
                ""  // notes
            };
            writer.WriteLine(string.Join(",", fields));
        }
    }

    private static string CsvEscape(string? val)
    {
        if (string.IsNullOrEmpty(val)) return "";
        if (!val.Contains(',') && !val.Contains('"') && !val.Contains('\n') && !val.Contains('\r'))
        {
            return val;
        }

        return new StringBuilder().Append('"').Append(val.Replace("\"", "\"\"")).Append('"').ToString();
    }
}
