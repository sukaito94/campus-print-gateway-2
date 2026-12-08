using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Diagnostics;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Ipc;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

/// <summary>Linux fake whose responses are scripted per call, including HTTP-level rejections.</summary>
internal sealed class ScriptedLinuxClient : ILinuxAccountingClient
{
    public Func<string, AuthorizeResponse>? OnAuthorize { get; set; }
    public Func<UsageEventPayload, UsageEventAck>? OnPostEvent { get; set; }

    public Task<AuthorizeResponse> AuthorizeAsync(string stationId, string cardUid, CancellationToken cancellationToken = default) =>
        Task.FromResult(OnAuthorize is null
            ? new AuthorizeResponse(false, "UNKNOWN_CARD", null, cardUid, null, 0, 0, true, 1)
            : OnAuthorize(cardUid));

    public Task<RosterSnapshotResponse> FetchRosterSnapshotAsync(int? sinceVersion = null, CancellationToken cancellationToken = default) =>
        throw new LinuxRequestRejectedException(401, "station deactivated");

    public Task<UsageEventAck> PostUsageEventAsync(UsageEventPayload payload, CancellationToken cancellationToken = default) =>
        Task.FromResult(OnPostEvent is null
            ? new UsageEventAck(payload.EventUid, "accepted_unverified", "PENDING_VERIFICATION", false, "ok")
            : OnPostEvent(payload));

    public Task<HeartbeatAck> SendHeartbeatAsync(HeartbeatPayload payload, CancellationToken cancellationToken = default) =>
        throw new LinuxRequestRejectedException(401, "station deactivated");
}

public sealed class ReviewHardeningTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteGatekeeperStore _store;
    private readonly FakeClock _clock;
    private readonly FakePrinterGateController _printer;
    private readonly ScriptedLinuxClient _linux;
    private readonly GatekeeperOptions _options;
    private readonly GatekeeperEngine _engine;

    public ReviewHardeningTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cpg_review_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SqliteGatekeeperStore(Path.Combine(_tempDir, "gatekeeper.db"), pooling: false);
        _store.InitializeSchema();
        _clock = new FakeClock();
        _printer = new FakePrinterGateController();
        _linux = new ScriptedLinuxClient
        {
            OnAuthorize = card => card switch
            {
                "CARD-A" => new AuthorizeResponse(true, "AUTHORIZED", "SYNTH-A", card, "2026-fall", 5, 0, true, 1),
                "CARD-B" => new AuthorizeResponse(true, "AUTHORIZED", "SYNTH-B", card, "2026-fall", 5, 0, true, 1),
                _ => new AuthorizeResponse(false, "UNKNOWN_CARD", null, card, null, 0, 0, true, 1)
            }
        };
        _options = new GatekeeperOptions
        {
            StationId = "win-kiosk-review",
            IdleTimeout = TimeSpan.FromSeconds(45),
            MaxSessionTtl = TimeSpan.FromMinutes(3),
            DrainStallTimeout = TimeSpan.FromMinutes(10),
            MaxFailedUnlockAttempts = 3,
            FailedUnlockWindow = TimeSpan.FromMinutes(1),
            FailedUnlockCooldown = TimeSpan.FromSeconds(30)
        };
        _engine = new GatekeeperEngine(_store, _linux, _printer, _clock, _options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private RawJobTelemetry Telemetry(string status = "PRINTING") => new()
    {
        CountSource = "SPOOLER_API",
        RawTotalPages = 3,
        RawJobStatus = status,
        ObservedAtUtc = _clock.UtcNow
    };

    [Fact]
    public async Task StationRejectedByLinux_DoesNotFallBackToOfflineCache()
    {
        _store.ReplaceRosterSnapshot(1, _clock.UtcNow, [new RosterEntry("SYNTH-A", "CARD-A", "ACTIVE")]);
        _linux.OnAuthorize = _ => throw new LinuxRequestRejectedException(401, "station deactivated");

        var res = await _engine.UnlockAsync("CARD-A");

        Assert.Equal(UnlockOutcome.Denied, res.Outcome);
        Assert.Equal("STATION_REJECTED_HTTP_401", res.Reason);
        Assert.Equal(GatekeeperState.Locked, _engine.State);
        Assert.True(_printer.IsLocked);
    }

    [Fact]
    public async Task UnknownCard_DoesNotEndOrDrainTheCurrentUsersSession()
    {
        Assert.Equal(UnlockOutcome.Unlocked, (await _engine.UnlockAsync("CARD-A")).Outcome);
        var sessionA = _engine.ActiveSession!.SessionId;
        await _engine.OnJobObservedAsync("M751-BW", 1, Telemetry());

        var stranger = await _engine.UnlockAsync("NOT-A-CARD");

        Assert.Equal(UnlockOutcome.Denied, stranger.Outcome);
        Assert.Equal(GatekeeperState.Unlocked, _engine.State);
        Assert.Equal(sessionA, _engine.ActiveSession!.SessionId);
        Assert.Null(_store.GetSessionCloseReason(sessionA));
    }

    [Fact]
    public async Task RepeatedDeniedCards_AreThrottled_ThenRecoverAfterCooldown()
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(UnlockOutcome.Denied, (await _engine.UnlockAsync($"GUESS-{i}")).Outcome);
        }

        // Even a valid card waits out the cooldown, so guessing cannot be interleaved with real swipes.
        var blocked = await _engine.UnlockAsync("CARD-A");
        Assert.Equal(UnlockOutcome.Throttled, blocked.Outcome);
        Assert.Equal("TOO_MANY_FAILED_UNLOCKS", blocked.Reason);

        _clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(UnlockOutcome.Unlocked, (await _engine.UnlockAsync("CARD-A")).Outcome);
    }

    [Fact]
    public async Task DeniedCardsSpreadOutsideTheWindow_AreNotThrottled()
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(UnlockOutcome.Denied, (await _engine.UnlockAsync($"TYPO-{i}")).Outcome);
            _clock.Advance(TimeSpan.FromSeconds(40));
        }

        Assert.Equal(UnlockOutcome.Unlocked, (await _engine.UnlockAsync("CARD-A")).Outcome);
    }

    [Fact]
    public async Task StuckDrain_IsAbandonedToReviewAfterStallTimeout_KeepingEventUid()
    {
        await _engine.UnlockAsync("CARD-A");
        var accepted = await _engine.OnJobObservedAsync("M751-BW", 7, Telemetry());
        Assert.Equal(GatekeeperState.Draining, await _engine.RequestLockAsync());

        // Progress (new telemetry) resets the stall clock.
        _clock.Advance(TimeSpan.FromMinutes(8));
        await _engine.OnJobObservedAsync("M751-BW", 7, Telemetry());
        _clock.Advance(TimeSpan.FromMinutes(8));
        Assert.Equal(GatekeeperState.Draining, await _engine.OnWatchdogTickAsync());
        Assert.Equal(UnlockOutcome.BlockedDraining, (await _engine.UnlockAsync("CARD-B")).Outcome);

        // No progress for the full stall timeout -> abandoned to outbox, station locks.
        _clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(GatekeeperState.Locked, await _engine.OnWatchdogTickAsync());
        Assert.Equal(0, _store.CountInFlightJobs());
        Assert.True(_printer.IsLocked);

        var record = Assert.Single(_store.GetAllOutboxRecords());
        Assert.Equal(accepted.EventUid, record.EventUid);
        var payload = JsonSerializer.Deserialize<UsageEventPayload>(record.PayloadJson)!;
        Assert.Equal("INTERRUPTED_BY_DRAIN_TIMEOUT", payload.RawJobStatus);
        Assert.Equal("SYNTH-A", payload.StudentId);
        Assert.EndsWith("+DRAIN_TIMEOUT", payload.CountSource);

        // The next student can use the kiosk again.
        Assert.Equal(UnlockOutcome.Unlocked, (await _engine.UnlockAsync("CARD-B")).Outcome);
    }

    [Fact]
    public async Task Outbox_ParksSchemaRejections_ButRetriesCredentialRejections()
    {
        await _engine.UnlockAsync("CARD-A");
        await _engine.OnJobObservedAsync("M751-BW", 1, Telemetry());
        await _engine.OnJobCompletedAsync("M751-BW", 1, Telemetry("COMPLETED"));
        await _engine.OnJobObservedAsync("M751-BW", 2, Telemetry());
        await _engine.OnJobCompletedAsync("M751-BW", 2, Telemetry("COMPLETED"));
        var uids = _store.GetAllOutboxRecords().Select(r => r.EventUid).ToList();

        _linux.OnPostEvent = p =>
        {
            if (p.EventUid == uids[0])
            {
                throw new LinuxRequestRejectedException(422, "extra fields not permitted");
            }
            throw new LinuxRequestRejectedException(401, "station deactivated");
        };

        var worker = new OutboxSyncWorker(_store, _linux, _clock, _options);
        var summary = await worker.FlushOnceAsync();

        Assert.Equal(1, summary.Conflicts);
        Assert.Equal(1, summary.Retried);
        var byUid = _store.GetAllOutboxRecords().ToDictionary(r => r.EventUid);
        Assert.Equal("CONFLICT", byUid[uids[0]].State);
        Assert.Equal("PENDING", byUid[uids[1]].State);
        Assert.Equal(1, byUid[uids[1]].RetryCount);
    }

    [Fact]
    public async Task Coordinator_SurvivesStationRejection_OnRosterAndHeartbeat()
    {
        var coordinator = new GatekeeperWorkerCoordinator(
            _engine, new OutboxSyncWorker(_store, _linux, _clock, _options), _store, _linux, _clock, _options);

        var cycle = await coordinator.RunMaintenanceCycleAsync();

        Assert.False(cycle.RosterSynced);
        Assert.False(cycle.HeartbeatSent);
    }

    [Fact]
    public void DenySid_RefusesGroupsThatContainSystemAndAdministrators()
    {
        const string sddl = "O:BAG:SYD:(A;;LCSWSDRCWDWO;;;BA)(A;;FA;;;SY)(A;;0x20008;;;WD)(A;;0x20008;;;BU)";

        foreach (var sid in new[] { "WD", "S-1-1-0", "AU", "S-1-5-11" })
        {
            Assert.Throws<InvalidOperationException>(() =>
                PrinterAclSddlHelper.BuildTestLockSddl(sddl, AclTestLockMode.DenySid, [sid]));
        }

        // remove-allow on Everyone stays possible, and deny on BU keeps working as before.
        PrinterAclSddlHelper.BuildTestLockSddl(sddl, AclTestLockMode.RemoveAllow, ["WD"]);
        var bu = PrinterAclSddlHelper.BuildTestLockSddl(sddl, AclTestLockMode.DenySid, ["BU"]);
        Assert.Contains("(D;;0x00000008;;;BU)", bu.AfterSddl);
    }

    [Fact]
    public async Task IpcServer_IdleOrOversizedClient_DoesNotBlockLaterRequests()
    {
        var dispatcher = new GatekeeperIpcDispatcher(_engine, _store, _clock, _options);
        var pipeName = $"cpg-review-{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var errors = new List<Exception>();
        var server = new NamedPipeIpcServer(
            pipeName, dispatcher, onError: ex => { lock (errors) errors.Add(ex); },
            requestReadTimeout: TimeSpan.FromMilliseconds(300));
        var serverTask = Task.Run(() => server.RunAsync(cts.Token), cts.Token);
        await Task.Delay(100, cts.Token);

        // 1. Connects and never sends anything.
        using (var idle = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await idle.ConnectAsync(2000, cts.Token);
            var status = await NamedPipeIpcClient.SendAsync(
                pipeName, new GatekeeperIpcRequest("get_status"), TimeSpan.FromSeconds(5), cts.Token);
            Assert.True(status.Ok);

            // Keep the idle client open past the read timeout so the server has to time it out.
            await Task.Delay(800, cts.Token);
        }

        // 2. Sends a huge line without a newline.
        using (var flood = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
        {
            await flood.ConnectAsync(2000, cts.Token);
            var junk = Encoding.UTF8.GetBytes(new string('x', NamedPipeIpcServer.MaxRequestChars + 10));
            try
            {
                await flood.WriteAsync(junk, cts.Token);
            }
            catch (IOException)
            {
                // Server may close the pipe before the whole buffer is written.
            }
        }

        var after = await NamedPipeIpcClient.SendAsync(
            pipeName, new GatekeeperIpcRequest("get_status"), TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(after.Ok);

        lock (errors)
        {
            Assert.Contains(errors, e => e is TimeoutException);
        }

        cts.Cancel();
        await serverTask;
    }
}
