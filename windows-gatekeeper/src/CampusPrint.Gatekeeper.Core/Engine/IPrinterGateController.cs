namespace CampusPrint.Gatekeeper.Core.Engine;

/// <summary>
/// Controls Windows printer queue gate state.
/// NOTE: Actual Windows printer ACL toggling / post-hoc job deletion reliability is an unverified
/// field-test hypothesis pending real Windows + HP M751 validation.
/// </summary>
public interface IPrinterGateController
{
    Task<bool> HasPendingUnauthorizedJobsAsync(CancellationToken cancellationToken = default);
    Task UnlockQueueAsync(CancellationToken cancellationToken = default);
    Task LockQueueAsync(CancellationToken cancellationToken = default);
    Task EnsureLockedAsync(CancellationToken cancellationToken = default);
}
