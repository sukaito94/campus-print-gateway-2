namespace CampusPrint.Gatekeeper.Core.Engine;

/// <summary>
/// Dry-run / integration placeholder controller that tracks logical lock state only and NEVER
/// alters Windows printer ACLs or deletes Spooler jobs.
/// Replace only after Matrix B field validation proves a reliable interception mechanism on HP M751.
/// </summary>
public sealed class DryRunNoOpPrinterGateController : IPrinterGateController
{
    private readonly Action<string>? _log;

    public bool IsLogicallyLocked { get; private set; } = true;

    public DryRunNoOpPrinterGateController(Action<string>? log = null)
    {
        _log = log;
    }

    public Task<bool> HasPendingUnauthorizedJobsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(false);

    public Task UnlockQueueAsync(CancellationToken cancellationToken = default)
    {
        IsLogicallyLocked = false;
        _log?.Invoke("DryRunNoOpPrinterGateController: logical state -> UNLOCKED (no OS ACL changed)");
        return Task.CompletedTask;
    }

    public Task LockQueueAsync(CancellationToken cancellationToken = default)
    {
        IsLogicallyLocked = true;
        _log?.Invoke("DryRunNoOpPrinterGateController: logical state -> LOCKED (no OS ACL changed)");
        return Task.CompletedTask;
    }

    public Task EnsureLockedAsync(CancellationToken cancellationToken = default)
    {
        IsLogicallyLocked = true;
        return Task.CompletedTask;
    }
}
