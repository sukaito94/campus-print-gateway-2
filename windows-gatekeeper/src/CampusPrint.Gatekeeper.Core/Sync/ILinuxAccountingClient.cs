using CampusPrint.Gatekeeper.Core.Models;

namespace CampusPrint.Gatekeeper.Core.Sync;

public sealed class LinuxUnavailableException : Exception
{
    public LinuxUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Linux was reachable but refused the request (HTTP 4xx other than 408/409/429), e.g. the station was
/// deactivated (401), the payload station_id mismatched (403) or the schema was rejected (422).
/// Unlike <see cref="LinuxUnavailableException"/> this must NOT trigger the offline roster fallback.
/// </summary>
public sealed class LinuxRequestRejectedException : Exception
{
    public LinuxRequestRejectedException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>Credential problems can be fixed by an operator, so queued events should be retried.</summary>
    public bool IsCredentialProblem => StatusCode is 401 or 403;
}

public sealed class ConflictingDuplicateEventException : Exception
{
    public ConflictingDuplicateEventException(string message)
        : base(message)
    {
    }
}

public interface ILinuxAccountingClient
{
    Task<AuthorizeResponse> AuthorizeAsync(
        string stationId,
        string cardUid,
        CancellationToken cancellationToken = default);

    Task<RosterSnapshotResponse> FetchRosterSnapshotAsync(
        int? sinceVersion = null,
        CancellationToken cancellationToken = default);

    Task<UsageEventAck> PostUsageEventAsync(
        UsageEventPayload payload,
        CancellationToken cancellationToken = default);

    Task<HeartbeatAck> SendHeartbeatAsync(
        HeartbeatPayload payload,
        CancellationToken cancellationToken = default);
}
