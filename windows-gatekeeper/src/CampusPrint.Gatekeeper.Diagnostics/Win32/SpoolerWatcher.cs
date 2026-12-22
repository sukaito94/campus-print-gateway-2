using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;

namespace CampusPrint.Gatekeeper.Diagnostics.Win32;

internal static class SpoolerWatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    public static void Watch(string printerName, string outputJsonlPath, int? durationSeconds, CancellationToken ct)
    {
        if (!WinSpoolNative.OpenPrinter(printerName, out var hPrinter, IntPtr.Zero))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Failed to open printer '{printerName}'.");
        }

        IntPtr hChange = IntPtr.Zero;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(outputJsonlPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            using var writer = new StreamWriter(outputJsonlPath, append: true);
            hChange = WinSpoolNative.FindFirstPrinterChangeNotification(
                hPrinter,
                WinSpoolNative.PRINTER_CHANGE_JOB,
                0,
                IntPtr.Zero);

            var deadline = durationSeconds.HasValue
                ? DateTimeOffset.UtcNow.AddSeconds(durationSeconds.Value)
                : DateTimeOffset.MaxValue;

            Console.WriteLine($"Watching Spooler queue '{printerName}' -> {outputJsonlPath} (pDocument excluded). Press Ctrl+C to stop.");

            var lastSnapshotByJob = new Dictionary<int, string>();
            while (!ct.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                var currentJobs = EnumerateJobs(hPrinter, printerName);
                var now = DateTimeOffset.UtcNow;

                foreach (var sample in currentJobs)
                {
                    var keySig = $"{sample.TotalPages}|{sample.PagesPrinted}|{sample.DmCopies}|{sample.DmDuplex}|{sample.DmColor}|{sample.StatusFlags}";
                    if (!lastSnapshotByJob.TryGetValue(sample.WindowsJobId, out var prevSig) || prevSig != keySig)
                    {
                        lastSnapshotByJob[sample.WindowsJobId] = keySig;
                        var line = JsonSerializer.Serialize(sample, JsonOptions);
                        writer.WriteLine(line);
                        writer.Flush();

                        Console.WriteLine(
                            $"[{now:O}] JobId={sample.WindowsJobId} TotalPages={sample.TotalPages} " +
                            $"PagesPrinted={sample.PagesPrinted} dmCopies={sample.DmCopies} " +
                            $"dmDuplex={sample.DmDuplex} dmColor={sample.DmColor} Status={sample.StatusText}");
                    }
                }

                // Track disappeared jobs as final observation marker
                var activeIds = currentJobs.Select(j => j.WindowsJobId).ToHashSet();
                foreach (var knownId in lastSnapshotByJob.Keys.Where(id => !activeIds.Contains(id)).ToList())
                {
                    var vanishSample = new SpoolerSampleRecord(
                        ObservedAtUtc: now,
                        PrinterName: printerName,
                        WindowsJobId: knownId,
                        TotalPages: null,
                        PagesPrinted: null,
                        DmFields: null,
                        DmCopies: null,
                        DmDuplex: null,
                        DmColor: null,
                        DmPaperSize: null,
                        DmCollate: null,
                        StatusFlags: 0,
                        StatusText: "REMOVED_FROM_QUEUE",
                        EventReason: "DISAPPEARED");
                    writer.WriteLine(JsonSerializer.Serialize(vanishSample, JsonOptions));
                    writer.Flush();
                    lastSnapshotByJob.Remove(knownId);
                }

                if (hChange != IntPtr.Zero && hChange != new IntPtr(-1))
                {
                    var wait = WinSpoolNative.WaitForSingleObject(hChange, 500);
                    if (wait == WinSpoolNative.WAIT_OBJECT_0)
                    {
                        if (WinSpoolNative.FindNextPrinterChangeNotification(hChange, out _, IntPtr.Zero, out var pNotify))
                        {
                            if (pNotify != IntPtr.Zero)
                            {
                                WinSpoolNative.FreePrinterNotifyInfo(pNotify);
                            }
                        }
                    }
                }
                else
                {
                    Thread.Sleep(500);
                }
            }
        }
        finally
        {
            if (hChange != IntPtr.Zero && hChange != new IntPtr(-1))
            {
                WinSpoolNative.FindClosePrinterChangeNotification(hChange);
            }
            WinSpoolNative.ClosePrinter(hPrinter);
        }
    }

    private static List<SpoolerSampleRecord> EnumerateJobs(IntPtr hPrinter, string fallbackPrinterName)
    {
        WinSpoolNative.EnumJobs(hPrinter, 0, 256, 2, IntPtr.Zero, 0, out var needed, out _);
        if (needed == 0)
        {
            return [];
        }

        var buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!WinSpoolNative.EnumJobs(hPrinter, 0, 256, 2, buffer, needed, out _, out var returned))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "EnumJobs level 2 failed.");
            }

            var results = new List<SpoolerSampleRecord>((int)returned);
            var structSize = Marshal.SizeOf<WinSpoolNative.JOB_INFO_2W>();
            var now = DateTimeOffset.UtcNow;

            for (int i = 0; i < returned; i++)
            {
                var ptr = IntPtr.Add(buffer, i * structSize);
                var job = Marshal.PtrToStructure<WinSpoolNative.JOB_INFO_2W>(ptr);
                // Deliberately ignore job.pDocument!
                var printerName = Marshal.PtrToStringUni(job.pPrinterName) ?? fallbackPrinterName;
                var dev = WinSpoolNative.ReadDevModeSafe(job.pDevMode);

                results.Add(new SpoolerSampleRecord(
                    ObservedAtUtc: now,
                    PrinterName: printerName,
                    WindowsJobId: unchecked((int)job.JobId),
                    TotalPages: unchecked((int)job.TotalPages),
                    PagesPrinted: unchecked((int)job.PagesPrinted),
                    DmFields: dev.DmFields,
                    DmCopies: dev.DmCopies,
                    DmDuplex: dev.DmDuplex,
                    DmColor: dev.DmColor,
                    DmPaperSize: dev.DmPaperSize,
                    DmCollate: dev.DmCollate,
                    StatusFlags: job.Status,
                    StatusText: WinSpoolNative.FormatJobStatusFlags(job.Status),
                    EventReason: "POLL_OR_NOTIFY"));
            }

            return results;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
