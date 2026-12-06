using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

public sealed class OutboxAndRestartRecoveryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public OutboxAndRestartRecoveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cpg_outbox_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "gatekeeper.db");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task OfflineUnlockFromSyncedCache_PersistsUuidAcrossRetries_And_CatchesUpOnline()
    {
        var store = new SqliteGatekeeperStore(_dbPath, pooling: false);
        store.InitializeSchema();
        var clock = new FakeClock();
        var printer = new FakePrinterGateController();
        var linux = new FakeLinuxClient
        {
            Snapshot = new RosterSnapshotResponse(
                3,
                "2026-12-06T10:00:00Z",
                false,
                [new RosterEntry("STU-OFFLINE", "NFC-777", "ACTIVE")])
        };
        var opts = new GatekeeperOptions
        {
            StationId = "win-kiosk-01",
            DefaultSyncBackoffBase = TimeSpan.FromSeconds(5),
            MaxSyncBackoff = TimeSpan.FromMinutes(1)
        };
        var worker = new OutboxSyncWorker(store, linux, clock, opts);
        var engine = new GatekeeperEngine(store, linux, printer, clock, opts);

        // 1. Sync roster while online
        Assert.True(await worker.SyncRosterSnapshotAsync());
        Assert.Equal(3, store.GetCachedRosterVersion());

        // 2. Linux goes offline
        linux.IsOffline = true;

        // Unknown card denied offline
        var unknown = await engine.UnlockAsync("NFC-UNKNOWN");
        Assert.Equal(UnlockOutcome.Denied, unknown.Outcome);
        Assert.Equal("OFFLINE_CARD_NOT_IN_CACHE", unknown.Reason);

        // Cached active card unlocks offline
        var offlineUnlock = await engine.UnlockAsync("nfc-777");
        Assert.Equal(UnlockOutcome.Unlocked, offlineUnlock.Outcome);
        Assert.Equal(AuthMode.OfflineCache, offlineUnlock.AuthMode);
        Assert.Equal("STU-OFFLINE", offlineUnlock.StudentId);

        // 3. Print completes -> outbox stores EventUid once
        var acc = await engine.OnJobObservedAsync("M751-BW", 55, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 3,
            RawPagesPrinted = 0,
            RawDmCopies = 1,
            RawJobStatus = "PRINTING",
            ObservedAtUtc = clock.UtcNow
        });
        var persistedUid = acc.EventUid!;
        await engine.OnJobCompletedAsync("M751-BW", 55, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 3,
            RawPagesPrinted = 3,
            RawDmCopies = 1,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = clock.UtcNow.AddSeconds(4)
        });
        Assert.Equal(1, store.CountPendingOutbox());

        // 4. First sync attempt fails offline -> stays PENDING with retry_count=1
        var s1 = await worker.FlushOnceAsync();
        Assert.Equal(1, s1.Attempted);
        Assert.Equal(1, s1.Retried);
        Assert.Equal(0, s1.Sent);

        // 5. Linux comes back online and clock advances past backoff -> catch-up sync succeeds with exact EventUid
        linux.IsOffline = false;
        clock.Advance(TimeSpan.FromSeconds(10));
        var s2 = await worker.FlushOnceAsync();
        Assert.Equal(1, s2.Sent);
        Assert.Equal(0, store.CountPendingOutbox());
        Assert.Single(linux.ReceivedEvents);
        Assert.Equal(persistedUid, linux.ReceivedEvents[0].EventUid);
        Assert.Equal("OFFLINE_CACHE", linux.ReceivedEvents[0].AuthMode);
    }

    [Fact]
    public async Task RestartRecovery_ReturnsToLocked_PreservesExactEventUid_And_ResetsSendingOutbox()
    {
        var clock = new FakeClock();
        var opts = new GatekeeperOptions { StationId = "win-kiosk-01" };

        string inFlightUid;
        string sendingOutboxUid;

        // Instance 1 before crash
        {
            var store1 = new SqliteGatekeeperStore(_dbPath, pooling: false);
            store1.InitializeSchema();
            var linux1 = new FakeLinuxClient();
            linux1.AuthorizeMap["C1"] = new AuthorizeResponse(true, "AUTHORIZED", "S1", "C1", "2026-fall", 5, 0, true, 1);
            var engine1 = new GatekeeperEngine(store1, linux1, new FakePrinterGateController(), clock, opts);

            await engine1.UnlockAsync("C1");

            // Job #1 completes to outbox and is stuck mid-flight in SENDING state during crash
            var j1 = await engine1.OnJobObservedAsync("M751-BW", 1, new RawJobTelemetry
            {
                CountSource = "SPOOLER_API",
                RawTotalPages = 2,
                RawPagesPrinted = 2,
                RawDmCopies = 1,
                RawJobStatus = "PRINTING",
                ObservedAtUtc = clock.UtcNow
            });
            sendingOutboxUid = j1.EventUid!;
            await engine1.OnJobCompletedAsync("M751-BW", 1, new RawJobTelemetry
            {
                CountSource = "SPOOLER_API",
                RawTotalPages = 2,
                RawPagesPrinted = 2,
                RawDmCopies = 1,
                RawJobStatus = "COMPLETED",
                ObservedAtUtc = clock.UtcNow.AddSeconds(2)
            });
            store1.ForceOutboxStateForTest(sendingOutboxUid, "SENDING");

            // Job #2 is still in in_flight_jobs when power/service dies
            var j2 = await engine1.OnJobObservedAsync("M751-Color", 2, new RawJobTelemetry
            {
                CountSource = "SPOOLER_API",
                RawTotalPages = 7,
                RawPagesPrinted = 3,
                RawDmCopies = 1,
                RawJobStatus = "PRINTING",
                ObservedAtUtc = clock.UtcNow.AddSeconds(3)
            });
            inFlightUid = j2.EventUid!;
        }

        // Instance 2 after restart
        clock.Advance(TimeSpan.FromMinutes(2));
        var store2 = new SqliteGatekeeperStore(_dbPath, pooling: false);
        store2.InitializeSchema();
        var linux2 = new FakeLinuxClient();
        var printer2 = new FakePrinterGateController();
        var engine2 = new GatekeeperEngine(store2, linux2, printer2, clock, opts);

        var summary = await engine2.RecoverOnStartupAsync();
        Assert.Equal(GatekeeperState.Locked, engine2.State);
        Assert.True(printer2.IsLocked);
        Assert.Equal(1, summary.ClosedSessions);
        Assert.Equal(1, summary.PromotedInFlightJobs);
        Assert.Equal(1, summary.ResetSendingOutboxEvents);
        Assert.Equal(0, store2.CountInFlightJobs());
        Assert.Equal(2, store2.CountPendingOutbox());

        var records = store2.GetAllOutboxRecords().ToDictionary(r => r.EventUid);
        Assert.True(records.ContainsKey(sendingOutboxUid));
        Assert.True(records.ContainsKey(inFlightUid));
        Assert.Equal("PENDING", records[sendingOutboxUid].State);
        Assert.Equal("PENDING", records[inFlightUid].State);

        var recoveredPayload = JsonSerializer.Deserialize<UsageEventPayload>(records[inFlightUid].PayloadJson)!;
        Assert.Equal(inFlightUid, recoveredPayload.EventUid);
        Assert.Equal("INTERRUPTED_BY_RESTART", recoveredPayload.RawJobStatus);
        Assert.EndsWith("+RESTART_RECOVERY", recoveredPayload.CountSource);
        Assert.Equal(7, recoveredPayload.RawTotalPages);
        Assert.Equal(3, recoveredPayload.RawPagesPrinted);

        // Flush recovers both events preserving exact persisted EventUids
        var worker2 = new OutboxSyncWorker(store2, linux2, clock, opts);
        var flush = await worker2.FlushOnceAsync();
        Assert.Equal(2, flush.Sent);
        Assert.Contains(linux2.ReceivedEvents, e => e.EventUid == sendingOutboxUid);
        Assert.Contains(linux2.ReceivedEvents, e => e.EventUid == inFlightUid);
    }

    [Fact]
    public async Task Conflict409_MarksOutboxConflict_WithoutInfiniteRetry()
    {
        var store = new SqliteGatekeeperStore(_dbPath, pooling: false);
        store.InitializeSchema();
        var clock = new FakeClock();
        var linux = new FakeLinuxClient
        {
            OnPostEvent = _ => throw new ConflictingDuplicateEventException("409 mismatch")
        };
        linux.AuthorizeMap["C1"] = new AuthorizeResponse(true, "AUTHORIZED", "S1", "C1", "2026-fall", 10, 0, true, 1);

        var opts = new GatekeeperOptions { StationId = "win-kiosk-01" };
        var engine = new GatekeeperEngine(store, linux, new FakePrinterGateController(), clock, opts);
        var worker = new OutboxSyncWorker(store, linux, clock, opts);

        await engine.UnlockAsync("C1");
        await engine.OnJobObservedAsync("M751-BW", 1, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 1,
            RawJobStatus = "PRINTING",
            ObservedAtUtc = clock.UtcNow
        });
        await engine.OnJobCompletedAsync("M751-BW", 1, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 1,
            RawPagesPrinted = 1,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = clock.UtcNow
        });

        var res = await worker.FlushOnceAsync();
        Assert.Equal(1, res.Conflicts);
        Assert.Equal(0, store.CountPendingOutbox());
        Assert.Equal("CONFLICT", store.GetAllOutboxRecords()[0].State);
    }
}
