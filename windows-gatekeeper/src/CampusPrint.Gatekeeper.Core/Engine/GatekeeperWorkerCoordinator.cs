using CampusPrint.Gatekeeper.Core.Ipc;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;

namespace CampusPrint.Gatekeeper.Core.Engine;

public sealed record MaintenanceCycleResult(
    GatekeeperState State,
    SyncBatchSummary OutboxSummary,
    bool RosterSynced,
    bool HeartbeatSent);

/// <summary>
/// Coordinates periodic maintenance ticks for a future Windows Service host:
/// watchdog expiration, outbox catch-up flush, periodic roster cache refresh, and station heartbeat.
/// </summary>
public sealed class GatekeeperWorkerCoordinator
{
    private readonly GatekeeperEngine _engine;
    private readonly OutboxSyncWorker _outboxWorker;
    private readonly SqliteGatekeeperStore _store;
    private readonly ILinuxAccountingClient _linuxClient;
    private readonly IClock _clock;
    private readonly GatekeeperOptions _options;
    private readonly TimeSpan _rosterSyncInterval;
    private readonly TimeSpan _heartbeatInterval;

    private DateTimeOffset? _lastRosterSyncUtc;
    private DateTimeOffset? _lastHeartbeatUtc;

    public GatekeeperWorkerCoordinator(
        GatekeeperEngine engine,
        OutboxSyncWorker outboxWorker,
        SqliteGatekeeperStore store,
        ILinuxAccountingClient linuxClient,
        IClock clock,
        GatekeeperOptions options,
        TimeSpan? rosterSyncInterval = null,
        TimeSpan? heartbeatInterval = null)
    {
        _engine = engine;
        _outboxWorker = outboxWorker;
        _store = store;
        _linuxClient = linuxClient;
        _clock = clock;
        _options = options;
        _rosterSyncInterval = rosterSyncInterval ?? TimeSpan.FromMinutes(5);
        _heartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(30);
    }

    public async Task<MaintenanceCycleResult> RunMaintenanceCycleAsync(CancellationToken cancellationToken = default)
    {
        var state = await _engine.OnWatchdogTickAsync(cancellationToken);
        var outboxSummary = await _outboxWorker.FlushOnceAsync(cancellationToken: cancellationToken);

        var now = _clock.UtcNow;
        bool rosterSynced = false;
        if (_lastRosterSyncUtc is null ||
            now - _lastRosterSyncUtc.Value >= _rosterSyncInterval ||
            _store.GetCachedRosterVersion() == 0)
        {
            rosterSynced = await _outboxWorker.SyncRosterSnapshotAsync(cancellationToken);
            if (rosterSynced)
            {
                _lastRosterSyncUtc = now;
            }
        }

        bool heartbeatSent = false;
        if (_lastHeartbeatUtc is null || now - _lastHeartbeatUtc.Value >= _heartbeatInterval)
        {
            try
            {
                await _linuxClient.SendHeartbeatAsync(
                    new HeartbeatPayload(
                        StationId: _options.StationId,
                        GatekeeperState: state.ToWireString(),
                        PendingOutboxCount: _store.CountPendingOutbox(),
                        ObservedAt: now),
                    cancellationToken);
                _lastHeartbeatUtc = now;
                heartbeatSent = true;
            }
            catch (LinuxUnavailableException)
            {
                heartbeatSent = false;
            }
            catch (LinuxRequestRejectedException)
            {
                heartbeatSent = false;
            }
        }

        return new MaintenanceCycleResult(state, outboxSummary, rosterSynced, heartbeatSent);
    }
}
