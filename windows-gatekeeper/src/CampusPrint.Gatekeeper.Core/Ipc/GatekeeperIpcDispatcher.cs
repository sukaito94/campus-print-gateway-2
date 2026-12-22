using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;

namespace CampusPrint.Gatekeeper.Core.Ipc;

/// <summary>
/// Hardware-independent dispatcher handling kiosk UI commands (get_status, unlock, request_lock)
/// against GatekeeperEngine and SqliteGatekeeperStore.
/// </summary>
public sealed class GatekeeperIpcDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly GatekeeperEngine _engine;
    private readonly SqliteGatekeeperStore _store;
    private readonly IClock _clock;
    private readonly GatekeeperOptions _options;

    public GatekeeperIpcDispatcher(
        GatekeeperEngine engine,
        SqliteGatekeeperStore store,
        IClock clock,
        GatekeeperOptions options)
    {
        _engine = engine;
        _store = store;
        _clock = clock;
        _options = options;
    }

    public async Task<string> HandleJsonLineAsync(string jsonLine, CancellationToken cancellationToken = default)
    {
        GatekeeperIpcRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<GatekeeperIpcRequest>(jsonLine, JsonOptions);
        }
        catch (JsonException ex)
        {
            var err = new GatekeeperIpcResponse(
                Ok: false,
                Code: "INVALID_JSON",
                Message: $"Malformed IPC JSON: {ex.Message}",
                Status: BuildStatus());
            return JsonSerializer.Serialize(err);
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Action))
        {
            var err = new GatekeeperIpcResponse(
                Ok: false,
                Code: "MISSING_ACTION",
                Message: "IPC request must specify a non-empty action.",
                Status: BuildStatus());
            return JsonSerializer.Serialize(err);
        }

        var resp = await HandleAsync(req, cancellationToken);
        return JsonSerializer.Serialize(resp);
    }

    public async Task<GatekeeperIpcResponse> HandleAsync(
        GatekeeperIpcRequest request,
        CancellationToken cancellationToken = default)
    {
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "get_status":
                return new GatekeeperIpcResponse(
                    Ok: true,
                    Code: "STATUS_OK",
                    Message: "Current station gatekeeper status.",
                    Status: BuildStatus());

            case "unlock":
                if (string.IsNullOrWhiteSpace(request.CardUid))
                {
                    return new GatekeeperIpcResponse(
                        Ok: false,
                        Code: "MISSING_CARD_UID",
                        Message: "card_uid is required for unlock.",
                        Status: BuildStatus());
                }

                var unlockRes = await _engine.UnlockAsync(request.CardUid, cancellationToken);
                var ok = unlockRes.Outcome is UnlockOutcome.Unlocked or UnlockOutcome.AlreadyUnlockedSameUser;
                return new GatekeeperIpcResponse(
                    Ok: ok,
                    Code: unlockRes.Reason,
                    Message: ok
                        ? $"Unlocked for student {unlockRes.StudentId} ({unlockRes.AuthMode?.ToWireString()})."
                        : $"Unlock rejected/blocked: {unlockRes.Reason}",
                    Status: BuildStatus());

            case "request_lock":
                var reason = string.IsNullOrWhiteSpace(request.Reason) ? "KIOSK_USER_LOCK" : request.Reason.Trim();
                var resultingState = await _engine.RequestLockAsync(reason, cancellationToken);
                return new GatekeeperIpcResponse(
                    Ok: true,
                    Code: resultingState == GatekeeperState.Draining ? "DRAINING_ACTIVE_JOB" : "LOCKED",
                    Message: resultingState == GatekeeperState.Draining
                        ? "Active print job finishing; station moved to DRAINING and will lock automatically."
                        : "Station locked.",
                    Status: BuildStatus());

            default:
                return new GatekeeperIpcResponse(
                    Ok: false,
                    Code: "UNKNOWN_ACTION",
                    Message: $"Unsupported IPC action: '{request.Action}'.",
                    Status: BuildStatus());
        }
    }

    public GatekeeperIpcStatus BuildStatus()
    {
        var now = _clock.UtcNow;
        var session = _engine.ActiveSession;

        int? idleRemaining = null;
        int? sessionRemaining = null;
        if (session is not null)
        {
            var idleLeft = (session.LastActivityAtUtc + _options.IdleTimeout) - now;
            idleRemaining = Math.Max(0, (int)Math.Ceiling(idleLeft.TotalSeconds));

            var ttlLeft = session.ExpiresAtUtc - now;
            sessionRemaining = Math.Max(0, (int)Math.Ceiling(ttlLeft.TotalSeconds));
        }

        return new GatekeeperIpcStatus(
            StationId: _options.StationId,
            State: _engine.State.ToWireString(),
            ActiveStudentId: session?.StudentId,
            AuthMode: session?.AuthMode.ToWireString(),
            ConfirmedBalance: session?.LastKnownBalance,
            NegativeBalancePermitted: true,
            RemainingIdleSeconds: idleRemaining,
            RemainingSessionSeconds: sessionRemaining,
            PendingOutboxCount: _store.CountPendingOutbox(),
            CachedRosterVersion: _store.GetCachedRosterVersion(),
            ObservedAtUtc: now);
    }
}
