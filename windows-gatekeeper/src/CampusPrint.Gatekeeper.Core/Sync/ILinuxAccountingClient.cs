using CampusPrint.Gatekeeper.Core.Models;

namespace CampusPrint.Gatekeeper.Core.Sync;

public sealed class LinuxUnavailableException : Exception
{
    public LinuxUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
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
