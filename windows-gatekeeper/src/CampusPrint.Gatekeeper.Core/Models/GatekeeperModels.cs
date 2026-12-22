using System.Text.Json.Serialization;

namespace CampusPrint.Gatekeeper.Core.Models;

public sealed record GatekeeperOptions
{
    public required string StationId { get; init; }
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(45);
    public TimeSpan MaxSessionTtl { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan DefaultSyncBackoffBase { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxSyncBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// DRAINING with no telemetry progress for this long (stuck/paused job, missed completion event)
    /// abandons the remaining in-flight jobs to the outbox as INTERRUPTED_BY_DRAIN_TIMEOUT and locks,
    /// so one stuck job cannot keep the station unusable for everyone after.
    /// </summary>
    public TimeSpan DrainStallTimeout { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>Denied unlocks (unknown/inactive card) allowed within <see cref="FailedUnlockWindow"/>.</summary>
    public int MaxFailedUnlockAttempts { get; init; } = 5;
    public TimeSpan FailedUnlockWindow { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan FailedUnlockCooldown { get; init; } = TimeSpan.FromMinutes(1);
}

public sealed record RosterEntry(
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("card_uid")] string CardUid,
    [property: JsonPropertyName("status")] string Status);

public sealed record RosterSnapshotResponse(
    [property: JsonPropertyName("roster_version")] int RosterVersion,
    [property: JsonPropertyName("updated_at")] string UpdatedAt,
    [property: JsonPropertyName("unchanged")] bool Unchanged,
    [property: JsonPropertyName("entries")] IReadOnlyList<RosterEntry> Entries);

public sealed record AuthorizeRequest(
    [property: JsonPropertyName("station_id")] string StationId,
    [property: JsonPropertyName("card_uid")] string CardUid,
    [property: JsonPropertyName("period_id")] string? PeriodId = null);

public sealed record AuthorizeResponse(
    [property: JsonPropertyName("allowed")] bool Allowed,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("student_id")] string? StudentId,
    [property: JsonPropertyName("card_uid")] string CardUid,
    [property: JsonPropertyName("period_id")] string? PeriodId,
    [property: JsonPropertyName("confirmed_balance")] int ConfirmedBalance,
    [property: JsonPropertyName("overage_units")] int OverageUnits,
    [property: JsonPropertyName("negative_balance_permitted")] bool NegativeBalancePermitted,
    [property: JsonPropertyName("roster_version")] int RosterVersion);

public sealed record HeartbeatPayload(
    [property: JsonPropertyName("station_id")] string StationId,
    [property: JsonPropertyName("gatekeeper_state")] string GatekeeperState,
    [property: JsonPropertyName("pending_outbox_count")] int PendingOutboxCount,
    [property: JsonPropertyName("observed_at")] DateTimeOffset ObservedAt);

public sealed record HeartbeatAck(
    [property: JsonPropertyName("station_id")] string StationId,
    [property: JsonPropertyName("recorded_at")] string RecordedAt,
    [property: JsonPropertyName("roster_version")] int RosterVersion);

/// <summary>
/// Raw printer telemetry captured from Spooler API / Event 307.
/// Intentionally excludes document titles, filenames, or spool contents.
/// </summary>
public sealed record RawJobTelemetry
{
    public required string CountSource { get; init; }
    public int? RawTotalPages { get; init; }
    public int? RawPagesPrinted { get; init; }
    public int? RawDmCopies { get; init; }
    public int? RawEvent307Pages { get; init; }
    public string? RawDuplex { get; init; }
    public string? RawColorMode { get; init; }
    public required string RawJobStatus { get; init; }
    public required DateTimeOffset ObservedAtUtc { get; init; }
}

/// <summary>
/// Wire payload matching linux-accounting UsageEventIn (extra="forbid").
/// </summary>
public sealed record UsageEventPayload(
    [property: JsonPropertyName("event_uid")] string EventUid,
    [property: JsonPropertyName("station_id")] string StationId,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("student_id")] string StudentId,
    [property: JsonPropertyName("card_uid")] string CardUid,
    [property: JsonPropertyName("auth_mode")] string AuthMode,
    [property: JsonPropertyName("printer_queue")] string PrinterQueue,
    [property: JsonPropertyName("windows_job_id")] int WindowsJobId,
    [property: JsonPropertyName("count_source")] string CountSource,
    [property: JsonPropertyName("raw_total_pages")] int? RawTotalPages,
    [property: JsonPropertyName("raw_pages_printed")] int? RawPagesPrinted,
    [property: JsonPropertyName("raw_dm_copies")] int? RawDmCopies,
    [property: JsonPropertyName("raw_event307_pages")] int? RawEvent307Pages,
    [property: JsonPropertyName("raw_duplex")] string? RawDuplex,
    [property: JsonPropertyName("raw_color_mode")] string? RawColorMode,
    [property: JsonPropertyName("raw_job_status")] string RawJobStatus,
    [property: JsonPropertyName("job_accepted_at")] DateTimeOffset JobAcceptedAt,
    [property: JsonPropertyName("job_observed_at")] DateTimeOffset JobObservedAt);

public sealed record UsageEventAck(
    [property: JsonPropertyName("event_uid")] string EventUid,
    [property: JsonPropertyName("outcome")] string Outcome,
    [property: JsonPropertyName("verification_status")] string VerificationStatus,
    [property: JsonPropertyName("confirmed_charge_created")] bool ConfirmedChargeCreated,
    [property: JsonPropertyName("detail")] string Detail);

public sealed record ActiveSession
{
    public required string SessionId { get; init; }
    public required string StationId { get; init; }
    public required string StudentId { get; init; }
    public required string CardUid { get; init; }
    public required AuthMode AuthMode { get; init; }
    public required DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset LastActivityAtUtc { get; set; }
    public required DateTimeOffset ExpiresAtUtc { get; init; }
    public int? LastKnownBalance { get; init; }
}

public sealed record TrackedJob
{
    public required string EventUid { get; init; }
    public required string StationId { get; init; }
    public required string SessionId { get; init; }
    public required string StudentId { get; init; }
    public required string CardUid { get; init; }
    public required AuthMode AuthMode { get; init; }
    public required string PrinterQueue { get; init; }
    public required int WindowsJobId { get; init; }
    public required DateTimeOffset AcceptedAtUtc { get; init; }
    public required RawJobTelemetry Telemetry { get; init; }
}

public sealed record OutboxRecord(
    string EventUid,
    string StationId,
    string PayloadJson,
    string State,
    int RetryCount,
    DateTimeOffset NextAttemptAtUtc,
    string? LastError,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? SentAtUtc);

public sealed record RecoverySummary(
    int ClosedSessions,
    int PromotedInFlightJobs,
    int ResetSendingOutboxEvents);

public enum UnlockOutcome
{
    Unlocked,
    AlreadyUnlockedSameUser,
    Denied,
    BlockedDraining,
    BlockedQueueNotEmpty,
    Throttled
}

public sealed record UnlockResult(
    UnlockOutcome Outcome,
    GatekeeperState State,
    string Reason,
    string? StudentId = null,
    AuthMode? AuthMode = null,
    int? ConfirmedBalance = null);

public enum JobAcceptOutcome
{
    AcceptedNew,
    UpdatedExisting,
    RejectedNotUnlocked
}

public sealed record JobAcceptResult(
    JobAcceptOutcome Outcome,
    string? EventUid,
    string? BoundStudentId,
    string? BoundSessionId,
    string Reason);

public enum JobCompleteOutcome
{
    EnqueuedToOutbox,
    NotTracked
}

public sealed record JobCompleteResult(
    JobCompleteOutcome Outcome,
    string? EventUid,
    GatekeeperState ResultingState);
