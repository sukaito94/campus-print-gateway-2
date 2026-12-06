using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Ipc;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

public sealed class IpcAndCoordinatorTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteGatekeeperStore _store;
    private readonly FakeClock _clock;
    private readonly FakePrinterGateController _printer;
    private readonly FakeLinuxClient _linux;
    private readonly GatekeeperOptions _options;
    private readonly GatekeeperEngine _engine;
    private readonly OutboxSyncWorker _worker;
    private readonly GatekeeperIpcDispatcher _ipc;
    private readonly GatekeeperWorkerCoordinator _coordinator;

    public IpcAndCoordinatorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cpg_ipc_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SqliteGatekeeperStore(Path.Combine(_tempDir, "gatekeeper.db"), pooling: false);
        _store.InitializeSchema();
        _clock = new FakeClock();
        _printer = new FakePrinterGateController();
        _linux = new FakeLinuxClient
        {
            Snapshot = new RosterSnapshotResponse(
                2,
                "2026-12-06T10:00:00Z",
                false,
                [new RosterEntry("SYNTH-01", "NFC-100", "ACTIVE")])
        };
        _linux.AuthorizeMap["NFC-100"] = new AuthorizeResponse(
            true, "AUTHORIZED", "SYNTH-01", "NFC-100", "2026-fall", -9, 9, true, 2);

        _options = new GatekeeperOptions
        {
            StationId = "win-kiosk-ipc",
            IdleTimeout = TimeSpan.FromSeconds(45),
            MaxSessionTtl = TimeSpan.FromMinutes(3),
            DefaultSyncBackoffBase = TimeSpan.FromSeconds(5),
            MaxSyncBackoff = TimeSpan.FromMinutes(1)
        };
        _engine = new GatekeeperEngine(_store, _linux, _printer, _clock, _options);
        _worker = new OutboxSyncWorker(_store, _linux, _clock, _options);
        _ipc = new GatekeeperIpcDispatcher(_engine, _store, _clock, _options);
        _coordinator = new GatekeeperWorkerCoordinator(
            _engine,
            _worker,
            _store,
            _linux,
            _clock,
            _options,
            rosterSyncInterval: TimeSpan.FromMinutes(5),
            heartbeatInterval: TimeSpan.FromSeconds(30));
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    [Fact]
    public async Task IpcDispatcher_HandlesGetStatus_UnlockNegativeBalance_RequestLockDraining_AndErrors()
    {
        // Bad JSON and missing action/card_uid/unknown action
        var badJson = JsonSerializer.Deserialize<GatekeeperIpcResponse>(await _ipc.HandleJsonLineAsync("{bad"))!;
        Assert.False(badJson.Ok);
        Assert.Equal("INVALID_JSON", badJson.Code);

        var missingCard = await _ipc.HandleAsync(new GatekeeperIpcRequest("unlock"));
        Assert.False(missingCard.Ok);
        Assert.Equal("MISSING_CARD_UID", missingCard.Code);

        var unknownAct = await _ipc.HandleAsync(new GatekeeperIpcRequest("set_acl_admin"));
        Assert.False(unknownAct.Ok);
        Assert.Equal("UNKNOWN_ACTION", unknownAct.Code);

        // Initial status
        var initStatus = await _ipc.HandleAsync(new GatekeeperIpcRequest("get_status"));
        Assert.True(initStatus.Ok);
        Assert.Equal("LOCKED", initStatus.Status.State);
        Assert.True(initStatus.Status.NegativeBalancePermitted);

        // Unlock with negative balance (-9) via JSON line
        var unlockJson = await _ipc.HandleJsonLineAsync("""{"action":"unlock","card_uid":"nfc-100"}""");
        var unlockResp = JsonSerializer.Deserialize<GatekeeperIpcResponse>(unlockJson)!;
        Assert.True(unlockResp.Ok);
        Assert.Equal("UNLOCKED", unlockResp.Status.State);
        Assert.Equal("SYNTH-01", unlockResp.Status.ActiveStudentId);
        Assert.Equal(-9, unlockResp.Status.ConfirmedBalance);
        Assert.Equal(45, unlockResp.Status.RemainingIdleSeconds);

        // Start a job, then request_lock -> moves to DRAINING (does not cancel job!)
        await _engine.OnJobObservedAsync("M751-BW", 11, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 3,
            RawJobStatus = "PRINTING",
            ObservedAtUtc = _clock.UtcNow
        });

        var drainingResp = await _ipc.HandleAsync(new GatekeeperIpcRequest("request_lock"));
        Assert.True(drainingResp.Ok);
        Assert.Equal("DRAINING_ACTIVE_JOB", drainingResp.Code);
        Assert.Equal("DRAINING", drainingResp.Status.State);

        // Finish job -> transitions back to LOCKED cleanly
        await _engine.OnJobCompletedAsync("M751-BW", 11, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 3,
            RawPagesPrinted = 3,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = _clock.UtcNow
        });
        var postStatus = await _ipc.HandleAsync(new GatekeeperIpcRequest("get_status"));
        Assert.Equal("LOCKED", postStatus.Status.State);
        Assert.Equal(1, postStatus.Status.PendingOutboxCount);
    }

    [Fact]
    public async Task WorkerCoordinator_RunsMaintenanceCycles_OnlineAndOfflineGracefully()
    {
        // Cycle 1 online: syncs roster (version 2) & sends heartbeat
        var c1 = await _coordinator.RunMaintenanceCycleAsync();
        Assert.Equal(GatekeeperState.Locked, c1.State);
        Assert.True(c1.RosterSynced);
        Assert.True(c1.HeartbeatSent);
        Assert.Equal(2, _store.GetCachedRosterVersion());

        // Go offline, unlock via IPC offline cache, complete job, run cycle while offline
        _linux.IsOffline = true;
        _clock.Advance(TimeSpan.FromMinutes(6));

        var unlockOffline = await _ipc.HandleAsync(new GatekeeperIpcRequest("unlock", "NFC-100"));
        Assert.True(unlockOffline.Ok);
        Assert.Equal("OFFLINE_CACHE", unlockOffline.Status.AuthMode);

        await _engine.OnJobObservedAsync("M751-BW", 21, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 2,
            RawJobStatus = "PRINTING",
            ObservedAtUtc = _clock.UtcNow
        });
        await _engine.OnJobCompletedAsync("M751-BW", 21, new RawJobTelemetry
        {
            CountSource = "SPOOLER_API",
            RawTotalPages = 2,
            RawPagesPrinted = 2,
            RawJobStatus = "COMPLETED",
            ObservedAtUtc = _clock.UtcNow
        });
        await _engine.RequestLockAsync();

        var c2 = await _coordinator.RunMaintenanceCycleAsync();
        Assert.False(c2.RosterSynced);
        Assert.False(c2.HeartbeatSent);
        Assert.Equal(1, c2.OutboxSummary.Retried);
        Assert.Equal(1, _store.CountPendingOutbox());

        // Come back online past retry backoff -> cycle flushes outbox, syncs roster & sends heartbeat
        _linux.IsOffline = false;
        _clock.Advance(TimeSpan.FromSeconds(10));
        var c3 = await _coordinator.RunMaintenanceCycleAsync();
        Assert.True(c3.RosterSynced);
        Assert.True(c3.HeartbeatSent);
        Assert.Equal(1, c3.OutboxSummary.Sent);
        Assert.Equal(0, _store.CountPendingOutbox());
        Assert.Single(_linux.ReceivedEvents);
    }

    [Fact]
    public async Task NamedPipeIpcServer_And_Client_EndToEnd_RoundTripsStatusUnlockAndLock()
    {
        var pipeName = $"cpg-test-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var server = new NamedPipeIpcServer(pipeName, _ipc);
        var serverTask = Task.Run(() => server.RunAsync(cts.Token), cts.Token);

        // Give pipe server loop a brief moment to open the first listening instance
        await Task.Delay(100, cts.Token);

        var status1 = await NamedPipeIpcClient.SendAsync(pipeName, new GatekeeperIpcRequest("get_status"), cancellationToken: cts.Token);
        Assert.True(status1.Ok);
        Assert.Equal("LOCKED", status1.Status.State);

        var unlock = await NamedPipeIpcClient.SendAsync(pipeName, new GatekeeperIpcRequest("unlock", "NFC-100"), cancellationToken: cts.Token);
        Assert.True(unlock.Ok);
        Assert.Equal("UNLOCKED", unlock.Status.State);
        Assert.Equal("SYNTH-01", unlock.Status.ActiveStudentId);
        Assert.Equal(-9, unlock.Status.ConfirmedBalance);

        var lockResp = await NamedPipeIpcClient.SendAsync(pipeName, new GatekeeperIpcRequest("request_lock", Reason: "PIPE_TEST"), cancellationToken: cts.Token);
        Assert.True(lockResp.Ok);
        Assert.Equal("LOCKED", lockResp.Status.State);

        cts.Cancel();
        await serverTask;
    }

    [Fact]
    public async Task DryRunNoOpPrinterGateController_TracksLogicalStateOnly()
    {
        var logs = new List<string>();
        var noop = new DryRunNoOpPrinterGateController(logs.Add);
        Assert.True(noop.IsLogicallyLocked);
        Assert.False(await noop.HasPendingUnauthorizedJobsAsync());

        await noop.UnlockQueueAsync();
        Assert.False(noop.IsLogicallyLocked);

        await noop.LockQueueAsync();
        Assert.True(noop.IsLogicallyLocked);
        Assert.Equal(2, logs.Count);
    }
}

