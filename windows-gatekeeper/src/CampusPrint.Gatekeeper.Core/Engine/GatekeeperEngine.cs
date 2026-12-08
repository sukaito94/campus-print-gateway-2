using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;

namespace CampusPrint.Gatekeeper.Core.Engine;

/// <summary>
/// Manages station LOCKED / UNLOCKED / DRAINING state machine, immutable per-job
/// session/student binding at job acceptance, two-user handoff protection, and crash recovery.
/// </summary>
public sealed class GatekeeperEngine
{
    private readonly SqliteGatekeeperStore _store;
    private readonly ILinuxAccountingClient _linuxClient;
    private readonly IPrinterGateController _printerGate;
    private readonly IClock _clock;
    private readonly GatekeeperOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private ActiveSession? _activeSession;
    private DateTimeOffset? _drainingSinceUtc;
    private readonly Queue<DateTimeOffset> _recentUnlockDenials = new();
    private DateTimeOffset? _unlockThrottledUntilUtc;

    public GatekeeperState State { get; private set; } = GatekeeperState.Locked;

    public ActiveSession? ActiveSession => _activeSession;

    public GatekeeperEngine(
        SqliteGatekeeperStore store,
        ILinuxAccountingClient linuxClient,
        IPrinterGateController printerGate,
        IClock clock,
        GatekeeperOptions options)
    {
        _store = store;
        _linuxClient = linuxClient;
        _printerGate = printerGate;
        _clock = clock;
        _options = options;
    }

    public async Task<RecoverySummary> RecoverOnStartupAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _activeSession = null;
            _drainingSinceUtc = null;
            State = GatekeeperState.Locked;
            var summary = _store.RecoverOnStartup(_clock.UtcNow);
            await _printerGate.LockQueueAsync(cancellationToken);
            return summary;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UnlockResult> UnlockAsync(string cardUid, CancellationToken cancellationToken = default)
    {
        var normCard = SqliteGatekeeperStore.NormalizeCardUid(cardUid);
        if (string.IsNullOrEmpty(normCard))
        {
            return new UnlockResult(UnlockOutcome.Denied, State, "EMPTY_CARD_UID");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (State == GatekeeperState.Draining)
            {
                return new UnlockResult(
                    UnlockOutcome.BlockedDraining,
                    State,
                    "PREVIOUS_USER_JOB_DRAINING");
            }

            if (State == GatekeeperState.Unlocked && _activeSession is not null)
            {
                if (string.Equals(_activeSession.CardUid, normCard, StringComparison.Ordinal))
                {
                    var nowRefresh = _clock.UtcNow;
                    _activeSession.LastActivityAtUtc = nowRefresh;
                    _store.UpdateSessionActivity(_activeSession.SessionId, nowRefresh);
                    return new UnlockResult(
                        UnlockOutcome.AlreadyUnlockedSameUser,
                        State,
                        "SAME_USER_REFRESHED",
                        _activeSession.StudentId,
                        _activeSession.AuthMode,
                        _activeSession.LastKnownBalance);
                }
            }

            var nowAttempt = _clock.UtcNow;
            if (_unlockThrottledUntilUtc is { } throttledUntil && nowAttempt < throttledUntil)
            {
                return new UnlockResult(UnlockOutcome.Throttled, State, "TOO_MANY_FAILED_UNLOCKS");
            }

            // Authenticate BEFORE touching the current session, so an unknown/inactive card cannot
            // end (or force into DRAINING) the session of the student currently at the kiosk.
            AuthMode authMode;
            string studentId;
            int? confirmedBalance = null;

            try
            {
                var authResp = await _linuxClient.AuthorizeAsync(_options.StationId, normCard, cancellationToken);
                if (!authResp.Allowed || string.IsNullOrWhiteSpace(authResp.StudentId))
                {
                    return Deny(authResp.Reason, nowAttempt);
                }

                // Negative balance is explicitly permitted and NEVER blocks unlock.
                authMode = AuthMode.Online;
                studentId = authResp.StudentId;
                confirmedBalance = authResp.ConfirmedBalance;
            }
            catch (LinuxRequestRejectedException ex)
            {
                // Linux is reachable but refused this station (e.g. deactivated: 401). This is NOT an
                // outage, so the offline roster cache must not be used to bypass the decision.
                return new UnlockResult(UnlockOutcome.Denied, State, $"STATION_REJECTED_HTTP_{ex.StatusCode}");
            }
            catch (LinuxUnavailableException)
            {
                var cached = _store.LookupCachedCard(normCard);
                if (cached is null)
                {
                    return Deny("OFFLINE_CARD_NOT_IN_CACHE", nowAttempt);
                }

                if (!string.Equals(cached.Status, "ACTIVE", StringComparison.OrdinalIgnoreCase))
                {
                    return Deny("OFFLINE_STUDENT_INACTIVE", nowAttempt);
                }

                authMode = AuthMode.OfflineCache;
                studentId = cached.StudentId;
            }

            if (State == GatekeeperState.Unlocked && _activeSession is not null)
            {
                // A different, valid student swipes while the previous user forgot to lock.
                if (_store.CountInFlightJobs() > 0)
                {
                    // Previous user still has active jobs -> enter DRAINING and keep those jobs
                    // strictly bound to previous user; reject immediate unlock for the new user.
                    EnterDraining();
                    return new UnlockResult(
                        UnlockOutcome.BlockedDraining,
                        State,
                        "PREVIOUS_USER_HAS_IN_FLIGHT_JOB");
                }

                // No active jobs -> cleanly close previous user's idle session and lock before switching.
                _store.CloseSession(_activeSession.SessionId, _clock.UtcNow, "REPLACED_BY_NEXT_USER");
                _activeSession = null;
                State = GatekeeperState.Locked;
                await _printerGate.LockQueueAsync(cancellationToken);
            }

            // Do not unlock if leftover unauthorized jobs are sitting in the Windows queue.
            if (await _printerGate.HasPendingUnauthorizedJobsAsync(cancellationToken))
            {
                return new UnlockResult(
                    UnlockOutcome.BlockedQueueNotEmpty,
                    State,
                    "PENDING_UNAUTHORIZED_JOBS_IN_QUEUE");
            }

            var now = _clock.UtcNow;
            var session = new ActiveSession
            {
                SessionId = Guid.NewGuid().ToString("D"),
                StationId = _options.StationId,
                StudentId = studentId,
                CardUid = normCard,
                AuthMode = authMode,
                StartedAtUtc = now,
                LastActivityAtUtc = now,
                ExpiresAtUtc = now + _options.MaxSessionTtl,
                LastKnownBalance = confirmedBalance
            };

            _store.CreateSession(session);
            _recentUnlockDenials.Clear();
            await _printerGate.UnlockQueueAsync(cancellationToken);
            _activeSession = session;
            State = GatekeeperState.Unlocked;

            return new UnlockResult(
                UnlockOutcome.Unlocked,
                State,
                "UNLOCKED",
                studentId,
                authMode,
                confirmedBalance);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JobAcceptResult> OnJobObservedAsync(
        string printerQueue,
        int windowsJobId,
        RawJobTelemetry telemetry,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var existing = _store.GetInFlightJob(printerQueue, windowsJobId);
            if (existing is not null)
            {
                // Job was already accepted and bound earlier. Preserve its EventUid, SessionId, and StudentId
                // even if state has transitioned to Draining.
                _store.UpdateInFlightTelemetry(printerQueue, windowsJobId, telemetry);
                if (_activeSession is not null &&
                    string.Equals(_activeSession.SessionId, existing.SessionId, StringComparison.Ordinal))
                {
                    var nowUpd = _clock.UtcNow;
                    _activeSession.LastActivityAtUtc = nowUpd;
                    _store.UpdateSessionActivity(_activeSession.SessionId, nowUpd);
                }

                return new JobAcceptResult(
                    JobAcceptOutcome.UpdatedExisting,
                    existing.EventUid,
                    existing.StudentId,
                    existing.SessionId,
                    "UPDATED_BOUND_JOB_TELEMETRY");
            }

            if (State != GatekeeperState.Unlocked || _activeSession is null)
            {
                return new JobAcceptResult(
                    JobAcceptOutcome.RejectedNotUnlocked,
                    null,
                    null,
                    null,
                    $"GATE_NOT_UNLOCKED:{State}");
            }

            var now = _clock.UtcNow;
            var eventUid = Guid.NewGuid().ToString("D");
            var bound = new TrackedJob
            {
                EventUid = eventUid,
                StationId = _options.StationId,
                SessionId = _activeSession.SessionId,
                StudentId = _activeSession.StudentId,
                CardUid = _activeSession.CardUid,
                AuthMode = _activeSession.AuthMode,
                PrinterQueue = printerQueue,
                WindowsJobId = windowsJobId,
                AcceptedAtUtc = now,
                Telemetry = telemetry
            };

            _store.InsertInFlightJob(bound);
            _activeSession.LastActivityAtUtc = now;
            _store.UpdateSessionActivity(_activeSession.SessionId, now);

            return new JobAcceptResult(
                JobAcceptOutcome.AcceptedNew,
                eventUid,
                bound.StudentId,
                bound.SessionId,
                "ACCEPTED_AND_BOUND");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<JobCompleteResult> OnJobCompletedAsync(
        string printerQueue,
        int windowsJobId,
        RawJobTelemetry finalTelemetry,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var eventUid = _store.CompleteJobToOutbox(printerQueue, windowsJobId, finalTelemetry, _clock.UtcNow);
            if (eventUid is null)
            {
                return new JobCompleteResult(JobCompleteOutcome.NotTracked, null, State);
            }

            if (_activeSession is not null)
            {
                var now = _clock.UtcNow;
                _activeSession.LastActivityAtUtc = now;
                _store.UpdateSessionActivity(_activeSession.SessionId, now);
            }

            if (State == GatekeeperState.Draining && _store.CountInFlightJobs() == 0)
            {
                await FinalizeLockInternalAsync("DRAIN_COMPLETED", cancellationToken);
            }

            return new JobCompleteResult(JobCompleteOutcome.EnqueuedToOutbox, eventUid, State);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GatekeeperState> RequestLockAsync(
        string reason = "MANUAL_USER_LOCK",
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (State == GatekeeperState.Locked)
            {
                await _printerGate.EnsureLockedAsync(cancellationToken);
                return State;
            }

            if (_store.CountInFlightJobs() > 0)
            {
                EnterDraining();
                return State;
            }

            await FinalizeLockInternalAsync(reason, cancellationToken);
            return State;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<GatekeeperState> OnWatchdogTickAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (State == GatekeeperState.Locked)
            {
                await _printerGate.EnsureLockedAsync(cancellationToken);
                return State;
            }

            if (State == GatekeeperState.Draining)
            {
                if (_store.CountInFlightJobs() == 0)
                {
                    await FinalizeLockInternalAsync("DRAIN_COMPLETED", cancellationToken);
                    return State;
                }

                // Stuck job (paused, jammed, missed completion event): once nothing has progressed for
                // DrainStallTimeout, hand the jobs to Linux for review instead of blocking the kiosk forever.
                var nowDrain = _clock.UtcNow;
                var drainingSince = _drainingSinceUtc ??= nowDrain;
                var lastProgress = _store.GetLatestInFlightObservedAt();
                var reference = lastProgress is { } lp && lp > drainingSince ? lp : drainingSince;
                if (nowDrain - reference >= _options.DrainStallTimeout)
                {
                    _store.AbandonInFlightJobsToOutbox(nowDrain, "INTERRUPTED_BY_DRAIN_TIMEOUT", "+DRAIN_TIMEOUT");
                    await FinalizeLockInternalAsync("DRAIN_STALL_TIMEOUT", cancellationToken);
                }
                return State;
            }

            if (_activeSession is null)
            {
                await _printerGate.LockQueueAsync(cancellationToken);
                State = GatekeeperState.Locked;
                return State;
            }

            var now = _clock.UtcNow;
            var idleExpired = now - _activeSession.LastActivityAtUtc >= _options.IdleTimeout;
            var ttlExpired = now >= _activeSession.ExpiresAtUtc;

            if (!idleExpired && !ttlExpired)
            {
                return State;
            }

            var closeReason = ttlExpired ? "SESSION_TTL_EXPIRED" : "IDLE_TIMEOUT_EXPIRED";
            if (_store.CountInFlightJobs() > 0)
            {
                EnterDraining();
                return State;
            }

            await FinalizeLockInternalAsync(closeReason, cancellationToken);
            return State;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task FinalizeLockInternalAsync(string closeReason, CancellationToken cancellationToken)
    {
        if (_activeSession is not null)
        {
            _store.CloseSession(_activeSession.SessionId, _clock.UtcNow, closeReason);
            _activeSession = null;
        }

        await _printerGate.LockQueueAsync(cancellationToken);
        State = GatekeeperState.Locked;
        _drainingSinceUtc = null;
    }

    private void EnterDraining()
    {
        if (State != GatekeeperState.Draining)
        {
            _drainingSinceUtc = _clock.UtcNow;
        }
        State = GatekeeperState.Draining;
    }

    /// <summary>
    /// Records a denied card and, after MaxFailedUnlockAttempts within FailedUnlockWindow, blocks further
    /// unlock attempts for FailedUnlockCooldown (slows card-UID guessing through the kiosk IPC).
    /// </summary>
    private UnlockResult Deny(string reason, DateTimeOffset nowUtc)
    {
        _recentUnlockDenials.Enqueue(nowUtc);
        while (_recentUnlockDenials.Count > 0 && nowUtc - _recentUnlockDenials.Peek() > _options.FailedUnlockWindow)
        {
            _recentUnlockDenials.Dequeue();
        }

        if (_options.MaxFailedUnlockAttempts > 0 && _recentUnlockDenials.Count >= _options.MaxFailedUnlockAttempts)
        {
            _unlockThrottledUntilUtc = nowUtc + _options.FailedUnlockCooldown;
            _recentUnlockDenials.Clear();
        }

        return new UnlockResult(UnlockOutcome.Denied, State, reason);
    }
}
