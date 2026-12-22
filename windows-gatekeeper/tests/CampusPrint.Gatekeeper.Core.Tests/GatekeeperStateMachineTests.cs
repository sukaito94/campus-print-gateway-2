using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using Xunit;

namespace CampusPrint.Gatekeeper.Core.Tests;

internal sealed class FakeClock : IClock
{
    public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    public void Advance(TimeSpan delta) => UtcNow += delta;
}

internal sealed class FakePrinterGateController : IPrinterGateController
{
    public bool PendingUnauthorizedJobs { get; set; }
    public bool IsLocked { get; private set; } = true;
    public int LockCalls { get; private set; }
    public int UnlockCalls { get; private set; }

    public Task<bool> HasPendingUnauthorizedJobsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(PendingUnauthorizedJobs);

    public Task UnlockQueueAsync(CancellationToken cancellationToken = default)
    {
        IsLocked = false;
        UnlockCalls++;
        return Task.CompletedTask;
    }

    public Task LockQueueAsync(CancellationToken cancellationToken = default)
    {
        IsLocked = true;
        LockCalls++;
        return Task.CompletedTask;
    }

    public Task EnsureLockedAsync(CancellationToken cancellationToken = default)
    {
        IsLocked = true;
        return Task.CompletedTask;
    }
}

internal sealed class FakeLinuxClient : ILinuxAccountingClient
{
    public bool IsOffline { get; set; }
    public Dictionary<string, AuthorizeResponse> AuthorizeMap { get; } = new(StringComparer.OrdinalIgnoreCase);
    public RosterSnapshotResponse Snapshot { get; set; } = new(1, "2026-12-06T10:00:00Z", false, []);
    public List<UsageEventPayload> ReceivedEvents { get; } = [];
    public Func<UsageEventPayload, UsageEventAck>? OnPostEvent { get; set; }

    public Task<AuthorizeResponse> AuthorizeAsync(string stationId, string cardUid, CancellationToken cancellationToken = default)
    {
        if (IsOffline) throw new LinuxUnavailableException("Simulated offline");
        if (AuthorizeMap.TryGetValue(cardUid, out var resp)) return Task.FromResult(resp);
        return Task.FromResult(new AuthorizeResponse(false, "UNKNOWN_CARD", null, cardUid, null, 0, 0, true, 1));
    }

    public Task<RosterSnapshotResponse> FetchRosterSnapshotAsync(int? sinceVersion = null, CancellationToken cancellationToken = default)
    {
        if (IsOffline) throw new LinuxUnavailableException("Simulated offline");
        if (sinceVersion.HasValue && sinceVersion.Value >= Snapshot.RosterVersion)
        {
            return Task.FromResult(new RosterSnapshotResponse(Snapshot.RosterVersion, Snapshot.UpdatedAt, true, []));
        }
        return Task.FromResult(Snapshot);
    }

    public Task<UsageEventAck> PostUsageEventAsync(UsageEventPayload payload, CancellationToken cancellationToken = default)
    {
        if (IsOffline) throw new LinuxUnavailableException("Simulated offline");
        ReceivedEvents.Add(payload);
        if (OnPostEvent is not null)
        {
            return Task.FromResult(OnPostEvent(payload));
        }

        var already = ReceivedEvents.Count(e => e.EventUid == payload.EventUid) > 1;
        return Task.FromResult(new UsageEventAck(
            payload.EventUid,
            already ? "duplicate_ignored" : "accepted_unverified",
            "PENDING_VERIFICATION",
            false,
            "ok"));
    }

    public Task<HeartbeatAck> SendHeartbeatAsync(HeartbeatPayload payload, CancellationToken cancellationToken = default)
    {
        if (IsOffline) throw new LinuxUnavailableException("Simulated offline");
        return Task.FromResult(new HeartbeatAck(payload.StationId, "2026-12-06T10:00:00Z", Snapshot.RosterVersion));
    }
}

public sealed class GatekeeperStateMachineTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SqliteGatekeeperStore _store;
    private readonly FakeClock _clock;
    private readonly FakePrinterGateController _printer;
    private readonly FakeLinuxClient _linux;
    private readonly GatekeeperEngine _engine;

    public GatekeeperStateMachineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cpg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _store = new SqliteGatekeeperStore(Path.Combine(_tempDir, "gatekeeper.db"), pooling: false);
        _store.InitializeSchema();
        _clock = new FakeClock();
        _printer = new FakePrinterGateController();
        _linux = new FakeLinuxClient();
        _engine = new GatekeeperEngine(_store, _linux, _printer, _clock, new GatekeeperOptions
        {
            StationId = "win-kiosk-01",
            IdleTimeout = TimeSpan.FromSeconds(30),
            MaxSessionTtl = TimeSpan.FromMinutes(3)
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true);
    }

    private static RawJobTelemetry MakeTelemetry(DateTimeOffset ts, int pages = 4, int copies = 1, string status = "SPOOLING") => new()
    {
        CountSource = "SPOOLER_API",
        RawTotalPages = pages,
        RawPagesPrinted = 0,
        RawDmCopies = copies,
        RawEvent307Pages = null,
        RawDuplex = "SIMPLEX",
        RawColorMode = "MONOCHROME",
        RawJobStatus = status,
        ObservedAtUtc = ts
    };

    [Fact]
    public async Task LockedState_RejectsNewJob_And_NegativeBalance_StillUnlocks()
    {
        Assert.Equal(GatekeeperState.Locked, _engine.State);

        var rej = await _engine.OnJobObservedAsync("M751-BW", 10, MakeTelemetry(_clock.UtcNow));
        Assert.Equal(JobAcceptOutcome.RejectedNotUnlocked, rej.Outcome);
        Assert.Equal(0, _store.CountInFlightJobs());

        _linux.AuthorizeMap["CARD-NEG"] = new AuthorizeResponse(
            Allowed: true,
            Reason: "AUTHORIZED",
            StudentId: "S1001",
            CardUid: "CARD-NEG",
            PeriodId: "2026-fall",
            ConfirmedBalance: -18,
            OverageUnits: 18,
            NegativeBalancePermitted: true,
            RosterVersion: 1);

        var unlock = await _engine.UnlockAsync("card-neg");
        Assert.Equal(UnlockOutcome.Unlocked, unlock.Outcome);
        Assert.Equal(GatekeeperState.Unlocked, _engine.State);
        Assert.Equal("S1001", unlock.StudentId);
        Assert.Equal(-18, unlock.ConfirmedBalance);
        Assert.False(_printer.IsLocked);
    }

    [Fact]
    public async Task TwoUserHandoff_WithInFlightJob_EntersDraining_AndPreservesImmutableBinding()
    {
        _linux.AuthorizeMap["CARD-A"] = new AuthorizeResponse(true, "AUTHORIZED", "STU-A", "CARD-A", "2026-fall", 10, 0, true, 1);
        _linux.AuthorizeMap["CARD-B"] = new AuthorizeResponse(true, "AUTHORIZED", "STU-B", "CARD-B", "2026-fall", 20, 0, true, 1);

        var uA = await _engine.UnlockAsync("CARD-A");
        Assert.Equal(UnlockOutcome.Unlocked, uA.Outcome);
        var sessionA = _engine.ActiveSession!.SessionId;

        // Student A submits job 101
        var accept = await _engine.OnJobObservedAsync("M751-BW", 101, MakeTelemetry(_clock.UtcNow, pages: 5, copies: 2));
        Assert.Equal(JobAcceptOutcome.AcceptedNew, accept.Outcome);
        Assert.Equal("STU-A", accept.BoundStudentId);
        var originalEventUid = accept.EventUid!;

        // Student A walks away without locking; Student B swipes immediately
        _clock.Advance(TimeSpan.FromSeconds(5));
        var uBWhileActive = await _engine.UnlockAsync("CARD-B");
        Assert.Equal(UnlockOutcome.BlockedDraining, uBWhileActive.Outcome);
        Assert.Equal(GatekeeperState.Draining, _engine.State);

        // Even while draining, updates to job 101 remain bound to Student A and cannot accept a new job for B
        var rejB = await _engine.OnJobObservedAsync("M751-BW", 102, MakeTelemetry(_clock.UtcNow));
        Assert.Equal(JobAcceptOutcome.RejectedNotUnlocked, rejB.Outcome);

        var updA = await _engine.OnJobObservedAsync("M751-BW", 101, MakeTelemetry(_clock.UtcNow, pages: 5, copies: 2, status: "PRINTING"));
        Assert.Equal(JobAcceptOutcome.UpdatedExisting, updA.Outcome);
        Assert.Equal(originalEventUid, updA.EventUid);
        Assert.Equal("STU-A", updA.BoundStudentId);
        Assert.Equal(sessionA, updA.BoundSessionId);

        // Job 101 finishes -> transitions to Locked and outbox keeps Student A + originalEventUid
        _clock.Advance(TimeSpan.FromSeconds(5));
        var comp = await _engine.OnJobCompletedAsync("M751-BW", 101, MakeTelemetry(_clock.UtcNow, pages: 5, copies: 2, status: "COMPLETED") with { RawPagesPrinted = 5 });
        Assert.Equal(JobCompleteOutcome.EnqueuedToOutbox, comp.Outcome);
        Assert.Equal(originalEventUid, comp.EventUid);
        Assert.Equal(GatekeeperState.Locked, comp.ResultingState);
        Assert.True(_printer.IsLocked);

        // Now Student B swipes and unlocks cleanly
        var uB = await _engine.UnlockAsync("CARD-B");
        Assert.Equal(UnlockOutcome.Unlocked, uB.Outcome);
        Assert.Equal("STU-B", uB.StudentId);
    }

    [Fact]
    public async Task TwoUserHandoff_WhenIdle_ClosesPreviousSession_AndSwitchesCleanly()
    {
        _linux.AuthorizeMap["CARD-A"] = new AuthorizeResponse(true, "AUTHORIZED", "STU-A", "CARD-A", "2026-fall", 10, 0, true, 1);
        _linux.AuthorizeMap["CARD-B"] = new AuthorizeResponse(true, "AUTHORIZED", "STU-B", "CARD-B", "2026-fall", 20, 0, true, 1);

        await _engine.UnlockAsync("CARD-A");
        var sessionA = _engine.ActiveSession!.SessionId;

        var uB = await _engine.UnlockAsync("CARD-B");
        Assert.Equal(UnlockOutcome.Unlocked, uB.Outcome);
        Assert.Equal("STU-B", uB.StudentId);
        Assert.Equal("REPLACED_BY_NEXT_USER", _store.GetSessionCloseReason(sessionA));
    }

    [Fact]
    public async Task WatchdogAndManualLock_TransitionCorrectly_And_QueueNotEmptyBlocksUnlock()
    {
        _linux.AuthorizeMap["CARD-A"] = new AuthorizeResponse(true, "AUTHORIZED", "STU-A", "CARD-A", "2026-fall", 10, 0, true, 1);
        await _engine.UnlockAsync("CARD-A");

        // Advance past idle timeout while idle -> Locked
        _clock.Advance(TimeSpan.FromSeconds(35));
        var state = await _engine.OnWatchdogTickAsync();
        Assert.Equal(GatekeeperState.Locked, state);
        Assert.True(_printer.IsLocked);

        // Queue has leftover unauthorized job -> refuse unlock
        _printer.PendingUnauthorizedJobs = true;
        var blocked = await _engine.UnlockAsync("CARD-A");
        Assert.Equal(UnlockOutcome.BlockedQueueNotEmpty, blocked.Outcome);
        Assert.Equal(GatekeeperState.Locked, _engine.State);
    }
}
