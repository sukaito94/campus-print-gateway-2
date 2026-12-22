using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;
using CampusPrint.Gatekeeper.Diagnostics.Win32;

namespace CampusPrint.Gatekeeper.Diagnostics;

internal static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help")
        {
            PrintUsage();
            return 0;
        }

        try
        {
            var cmd = args[0].ToLowerInvariant();
            var rest = args[1..];

            return cmd switch
            {
                "watch-spooler" => RunWatchSpooler(rest),
                "read-event307" => RunReadEvent307(rest),
                "correlate" => RunCorrelate(rest),
                "acl" => RunAcl(rest),
                _ => UnknownCommand(cmd)
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 2;
        }
    }

    private static int RunWatchSpooler(string[] args)
    {
        var opts = ParseOptions(args);
        var printer = Require(opts, "--printer");
        var output = Require(opts, "--output");
        int? duration = opts.TryGetValue("--duration-sec", out var d) ? int.Parse(d) : null;

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        SpoolerWatcher.Watch(printer, output, duration, cts.Token);
        return 0;
    }

    private static int RunReadEvent307(string[] args)
    {
        var opts = ParseOptions(args);
        var output = Require(opts, "--output");
        opts.TryGetValue("--printer", out var printer);
        int? sinceMinutes = opts.TryGetValue("--since-minutes", out var m) ? int.Parse(m) : null;

        Event307Reader.ReadAndExport(output, printer, sinceMinutes);
        return 0;
    }

    private static int RunCorrelate(string[] args)
    {
        var opts = ParseOptions(args);
        var spoolerPath = Require(opts, "--spooler");
        var event307Path = Require(opts, "--event307");
        var outputCsv = Require(opts, "--output");

        var spoolerSamples = ReadJsonl<SpoolerSampleRecord>(spoolerPath);
        var eventRecords = ReadJsonl<Event307Record>(event307Path);
        var correlated = SpoolerEventCorrelator.Correlate(spoolerSamples, eventRecords);

        var dir = Path.GetDirectoryName(Path.GetFullPath(outputCsv));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        using var writer = new StreamWriter(outputCsv, append: false);
        SpoolerEventCorrelator.WriteCorrelationCsv(correlated, writer);
        Console.WriteLine($"Wrote {correlated.Count} correlated row(s) -> {outputCsv}");
        return 0;
    }

    private static int RunAcl(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        var sub = args[0].ToLowerInvariant();
        var opts = ParseOptions(args[1..]);
        var printer = Require(opts, "--printer");
        bool apply = opts.ContainsKey("--apply");
        bool force = opts.ContainsKey("--force");

        switch (sub)
        {
            case "inspect":
                PrinterAclService.Inspect(printer);
                return 0;

            case "backup":
                var backupOut = Require(opts, "--backup-file");
                PrinterAclService.Backup(printer, backupOut, force);
                return 0;

            case "test-lock":
                var lockBackup = Require(opts, "--backup-file");
                var modeStr = opts.TryGetValue("--mode", out var m) ? m.ToLowerInvariant() : "remove-allow";
                var mode = modeStr switch
                {
                    "remove-allow" => AclTestLockMode.RemoveAllow,
                    "deny-sid" => AclTestLockMode.DenySid,
                    _ => throw new ArgumentException($"Unknown --mode '{modeStr}' (expected remove-allow or deny-sid)")
                };
                var sids = opts.TryGetValue("--target-sid", out var s)
                    ? s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : ["WD", "BU"];
                PrinterAclService.TestLock(printer, lockBackup, mode, sids, apply);
                return 0;

            case "restore":
                var restoreBackup = Require(opts, "--backup-file");
                PrinterAclService.Restore(printer, restoreBackup, apply);
                return 0;

            default:
                return UnknownCommand($"acl {sub}");
        }
    }

    private static List<T> ReadJsonl<T>(string path)
    {
        var items = new List<T>();
        foreach (var line in File.ReadLines(path))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var obj = JsonSerializer.Deserialize<T>(line);
            if (obj is not null) items.Add(obj);
        }
        return items;
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (!token.StartsWith("--", StringComparison.Ordinal))
            {
                throw new ArgumentException($"Unexpected positional argument: {token}");
            }

            if (token is "--apply" or "--dry-run" or "--force")
            {
                dict[token] = "true";
                continue;
            }

            if (i + 1 >= args.Length)
            {
                throw new ArgumentException($"Missing value for option {token}");
            }

            dict[token] = args[++i];
        }

        return dict;
    }

    private static string Require(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"Missing required option {key}");

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command: {cmd}");
        PrintUsage();
        return 1;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            CampusPrint.Gatekeeper.Diagnostics - Windows Field Diagnostics Tool

            Commands:
              watch-spooler  --printer "<name>" --output <spooler.jsonl> [--duration-sec N]
              read-event307  --output <event307.jsonl> [--printer "<name>"] [--since-minutes N]
              correlate      --spooler <spooler.jsonl> --event307 <event307.jsonl> --output <report.csv>

              acl inspect    --printer "<name>"
              acl backup     --printer "<name>" --backup-file <acl_backup.json> [--force]
              acl test-lock  --printer "<name>" --backup-file <acl_backup.json> [--mode remove-allow|deny-sid] [--target-sid WD,BU] [--dry-run | --apply]
              acl restore    --printer "<name>" --backup-file <acl_backup.json> [--dry-run | --apply]

            Safety defaults:
              - Document names (pDocument / Param2) are NEVER read or recorded.
              - 'acl test-lock' and 'acl restore' default to dry-run; --apply requires a SHA-256 verified backup.
              - Refuses to lock or deny LocalSystem (SY) or Administrators (BA).
            """);
    }
}
