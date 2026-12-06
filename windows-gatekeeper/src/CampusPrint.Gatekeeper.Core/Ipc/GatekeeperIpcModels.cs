using System.Text.Json.Serialization;
using CampusPrint.Gatekeeper.Core.Models;

namespace CampusPrint.Gatekeeper.Core.Ipc;

public static class GatekeeperStateExtensions
{
    public static string ToWireString(this GatekeeperState state) => state switch
    {
        GatekeeperState.Locked => "LOCKED",
        GatekeeperState.Unlocked => "UNLOCKED",
        GatekeeperState.Draining => "DRAINING",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null)
    };
}

/// <summary>
/// Kiosk UI -> Service IPC command contract (Named Pipe / local JSON-lines).
/// Exposes only standard-user kiosk actions; never exposes station API keys or admin ACL operations.
/// </summary>
public sealed record GatekeeperIpcRequest(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("card_uid")] string? CardUid = null,
    [property: JsonPropertyName("reason")] string? Reason = null);

public sealed record GatekeeperIpcStatus(
    [property: JsonPropertyName("station_id")] string StationId,
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("active_student_id")] string? ActiveStudentId,
    [property: JsonPropertyName("auth_mode")] string? AuthMode,
    [property: JsonPropertyName("confirmed_balance")] int? ConfirmedBalance,
    [property: JsonPropertyName("negative_balance_permitted")] bool NegativeBalancePermitted,
    [property: JsonPropertyName("remaining_idle_seconds")] int? RemainingIdleSeconds,
    [property: JsonPropertyName("remaining_session_seconds")] int? RemainingSessionSeconds,
    [property: JsonPropertyName("pending_outbox_count")] int PendingOutboxCount,
    [property: JsonPropertyName("cached_roster_version")] int CachedRosterVersion,
    [property: JsonPropertyName("observed_at_utc")] DateTimeOffset ObservedAtUtc);

public sealed record GatekeeperIpcResponse(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("code")] string Code,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("status")] GatekeeperIpcStatus Status);
