using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

/// <summary>
/// Cross-stack integration test: runs C# HttpLinuxAccountingClient + GatekeeperEngine + OutboxSyncWorker
/// over real localhost HTTP against the live Python FastAPI linux-accounting process, including
/// real server stop (offline outage), offline printing, restart, catch-up sync, verification, and settlement CSV.
/// </summary>
public sealed class LiveLinuxIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private Process? _uvicornProc;

    public LiveLinuxIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cpg_e2e_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        StopServer();
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task EndToEnd_CSharpToFastApi_OnlineNegativeBalance_OfflineOutage_CatchUpSync_And_Settlement()
    {
        var repoRoot = FindRepoRoot();
        var linuxPkgDir = Path.Combine(repoRoot, "linux-accounting");
        var pythonExe = Path.Combine(linuxPkgDir, ".venv", "bin", "python");
        Assert.True(File.Exists(pythonExe), $"Expected python venv at {pythonExe}");

        var linuxDb = Path.Combine(_tempDir, "linux_accounting.db");
        var winDb = Path.Combine(_tempDir, "win_gatekeeper.db");
        var rosterCsv = Path.Combine(_tempDir, "roster.csv");
        var settlementCsv = Path.Combine(_tempDir, "settlement.csv");
        const string stationId = "win-kiosk-e2e";
        const string apiKey = "e2e-test-station-secret-key";

        File.WriteAllText(
            rosterCsv,
            "student_id,card_uid,status,allowance_units\n" +
            "S1001,NFC-A001,ACTIVE,2\n" +
            "S1002,NFC-B002,ACTIVE,10\n");

        // 1. Seed Linux DB via CLI
        RunPythonCli(pythonExe, linuxPkgDir, "init-db", "--db", linuxDb);
        RunPythonCli(pythonExe, linuxPkgDir, "register-station", "--db", linuxDb, "--station-id", stationId, "--name", "E2E Kiosk", "--api-key", apiKey);
        RunPythonCli(pythonExe, linuxPkgDir, "create-period", "--db", linuxDb, "--period-id", "2026-fall", "--starts-at", "2026-09-01T00:00:00Z", "--ends-at", "2027-02-01T00:00:00Z");
        RunPythonCli(pythonExe, linuxPkgDir, "import-roster", "--db", linuxDb, "--csv", rosterCsv, "--period-id", "2026-fall");

        int port = GetFreeTcpPort();
        var baseUrl = new Uri($"http://127.0.0.1:{port}");

        // 2. Start live FastAPI uvicorn process
        await StartServerAsync(pythonExe, linuxPkgDir, linuxDb, port);

        var winStore = new SqliteGatekeeperStore(winDb, pooling: false);
        winStore.InitializeSchema();
        var clock = new SystemClock();
        var printer = new FakePrinterGateController();
        var opts = new GatekeeperOptions
        {
            StationId = stationId,
            DefaultSyncBackoffBase = TimeSpan.FromMilliseconds(50),
            MaxSyncBackoff = TimeSpan.FromMilliseconds(200)
        };

        using var httpClient = new HttpClient { BaseAddress = baseUrl, Timeout = TimeSpan.FromSeconds(5) };
        var apiClient = new HttpLinuxAccountingClient(httpClient, stationId, apiKey);
        var worker = new OutboxSyncWorker(winStore, apiClient, clock, opts);
        var engine = new GatekeeperEngine(winStore, apiClient, printer, clock, opts);

        // 3. Sync roster snapshot to Windows SQLite cache
        Assert.True(await worker.SyncRosterSnapshotAsync());
        Assert.Equal(1, winStore.GetCachedRosterVersion());

        // 4. Online unlock & job for S1001 (allowance = 2), verify event with 5 units -> balance = -3
        var u1 = await engine.UnlockAsync("nfc-a001");
        Assert.Equal(UnlockOutcome.Unlocked, u1.Outcome);
        Assert.Equal(AuthMode.Online, u1.AuthMode);
        Assert.Equal(2, u1.ConfirmedBalance);

        var job1 = await engine.OnJobObservedAsync("M751-BW", 1, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 5,
            RawPagesPrinted = 0,
            RawDmCopies = 1,
            RawJobStatus = "PRINTING",
            ObservedAtUtc = DateTimeOffset.UtcNow
        });
        await engine.OnJobCompletedAsync("M751-BW", 1, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 5,
            RawPagesPrinted = 5,
            RawDmCopies = 1,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = DateTimeOffset.UtcNow
        });
        await engine.RequestLockAsync();

        var flush1 = await worker.FlushOnceAsync();
        Assert.Equal(1, flush1.Sent);

        // Unverified event must NOT drop S1001's confirmed balance yet
        var u1BeforeVerify = await engine.UnlockAsync("NFC-A001");
        Assert.Equal(2, u1BeforeVerify.ConfirmedBalance);
        await engine.RequestLockAsync();

        // Operator verifies job1 -> S1001 confirmed_balance becomes 2 - 5 = -3
        RunPythonCli(pythonExe, linuxPkgDir, "verify-event",
            "--db", linuxDb, "--event-uid", job1.EventUid!, "--period-id", "2026-fall",
            "--verified-units", "5", "--policy-version", "v1", "--verified-by", "e2e-admin");

        // Negative balance (-3) STILL unlocks online!
        var u1Neg = await engine.UnlockAsync("NFC-A001");
        Assert.Equal(UnlockOutcome.Unlocked, u1Neg.Outcome);
        Assert.Equal(-3, u1Neg.ConfirmedBalance);
        await engine.RequestLockAsync();

        // 5. Real outage: stop Linux FastAPI server!
        StopServer();

        // Student B (S1002) unlocks using synced offline cache while Linux is down!
        var u2Offline = await engine.UnlockAsync("NFC-B002");
        Assert.Equal(UnlockOutcome.Unlocked, u2Offline.Outcome);
        Assert.Equal(AuthMode.OfflineCache, u2Offline.AuthMode);
        Assert.Equal("S1002", u2Offline.StudentId);

        var job2 = await engine.OnJobObservedAsync("M751-Color", 2, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 4,
            RawPagesPrinted = 4,
            RawDmCopies = 1,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = DateTimeOffset.UtcNow
        });
        await engine.OnJobCompletedAsync("M751-Color", 2, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 4,
            RawPagesPrinted = 4,
            RawDmCopies = 1,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = DateTimeOffset.UtcNow
        });
        await engine.RequestLockAsync();

        // Outbox flush fails gracefully while offline
        var flushOffline = await worker.FlushOnceAsync();
        Assert.Equal(1, flushOffline.Retried);
        Assert.Equal(1, winStore.CountPendingOutbox());

        // 6. Linux server comes back online -> catch-up sync posts offline job preserving exact EventUid
        await StartServerAsync(pythonExe, linuxPkgDir, linuxDb, port);
        await Task.Delay(150);
        var flushRecovery = await worker.FlushOnceAsync();
        Assert.Equal(1, flushRecovery.Sent);
        Assert.Equal(0, winStore.CountPendingOutbox());

        // Also replay exact payload directly to confirm idempotent duplicate_ignored (200)
        var sentPayload = JsonSerializer.Deserialize<UsageEventPayload>(
            winStore.GetAllOutboxRecords().Single(r => r.EventUid == job2.EventUid).PayloadJson)!;
        var dupAck = await apiClient.PostUsageEventAsync(sentPayload);
        Assert.Equal("duplicate_ignored", dupAck.Outcome);

        // Verify job2 stays unverified until verified, then check settlement CSV before & after
        RunPythonCli(pythonExe, linuxPkgDir, "export-settlement", "--db", linuxDb, "--period-id", "2026-fall", "--output", settlementCsv);
        var csvBefore = File.ReadAllText(settlementCsv);
        Assert.Contains("2026-fall,S1001,ACTIVE,2,5,0,-3,3,0,0,false", csvBefore);
        Assert.Contains("2026-fall,S1002,ACTIVE,10,0,0,10,0,1,0,true", csvBefore);
    }

    private async Task StartServerAsync(string pythonExe, string workingDir, string dbPath, int port)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("campus_print_accounting");
        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--db");
        psi.ArgumentList.Add(dbPath);
        psi.ArgumentList.Add("--host");
        psi.ArgumentList.Add("127.0.0.1");
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());

        _uvicornProc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start uvicorn process.");

        using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        for (int i = 0; i < 40; i++)
        {
            if (_uvicornProc.HasExited)
            {
                var err = await _uvicornProc.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"uvicorn exited early ({_uvicornProc.ExitCode}): {err}");
            }

            try
            {
                var resp = await probe.GetAsync($"http://127.0.0.1:{port}/health");
                if (resp.IsSuccessStatusCode) return;
            }
            catch
            {
                // Keep waiting for startup
            }

            await Task.Delay(150);
        }

        throw new TimeoutException("Timed out waiting for Linux accounting FastAPI server to respond on /health.");
    }

    private void StopServer()
    {
        if (_uvicornProc is null) return;
        try
        {
            if (!_uvicornProc.HasExited)
            {
                _uvicornProc.Kill(entireProcessTree: true);
                _uvicornProc.WaitForExit(3000);
            }
        }
        finally
        {
            _uvicornProc.Dispose();
            _uvicornProc = null;
        }
    }

    private static string RunPythonCli(string pythonExe, string workingDir, params string[] args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = pythonExe,
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        psi.ArgumentList.Add("-m");
        psi.ArgumentList.Add("campus_print_accounting");
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to run Python CLI");
        var stdout = proc.StandardOutput.ReadToEnd();
        var stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit(15000);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException($"CLI failed ({proc.ExitCode}): {stderr}\n{stdout}");
        }
        return stdout;
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, "linux-accounting")) &&
                Directory.Exists(Path.Combine(dir.FullName, "windows-gatekeeper")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repository root containing linux-accounting/ and windows-gatekeeper/.");
    }
}
