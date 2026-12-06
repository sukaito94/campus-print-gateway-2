using CampusPrint.Gatekeeper.Core.Engine;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CampusPrint.Gatekeeper.Service;

public sealed class GatekeeperMaintenanceHostedService : BackgroundService
{
    private readonly GatekeeperEngine _engine;
    private readonly GatekeeperWorkerCoordinator _coordinator;
    private readonly GatekeeperServiceConfig _config;
    private readonly ILogger<GatekeeperMaintenanceHostedService> _logger;

    public GatekeeperMaintenanceHostedService(
        GatekeeperEngine engine,
        GatekeeperWorkerCoordinator coordinator,
        GatekeeperServiceConfig config,
        ILogger<GatekeeperMaintenanceHostedService> logger)
    {
        _engine = engine;
        _coordinator = coordinator;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var recovery = await _engine.RecoverOnStartupAsync(stoppingToken);
        _logger.LogInformation(
            "Startup recovery complete for station {StationId}: state={State}, closed_sessions={ClosedSessions}, " +
            "promoted_in_flight={PromotedInFlight}, reset_sending_outbox={ResetOutbox}",
            _config.StationId,
            _engine.State,
            recovery.ClosedSessions,
            recovery.PromotedInFlightJobs,
            recovery.ResetSendingOutboxEvents);

        _logger.LogWarning(
            "DryRunNoOpPrinterGateController is active: physical printer queue blocking is NOT enforced until " +
            "Windows + HP M751 Matrix B field validation passes and a validated IPrinterGateController is wired.");

        var interval = TimeSpan.FromSeconds(Math.Max(1, _config.MaintenanceIntervalSeconds));
        using var timer = new PeriodicTimer(interval);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var cycle = await _coordinator.RunMaintenanceCycleAsync(stoppingToken);
                if (cycle.OutboxSummary.Sent > 0 || cycle.OutboxSummary.Conflicts > 0 || cycle.RosterSynced)
                {
                    _logger.LogInformation(
                        "Cycle summary: state={State}, sent={Sent}, retried={Retried}, conflicts={Conflicts}, roster_synced={RosterSynced}, heartbeat={Heartbeat}",
                        cycle.State,
                        cycle.OutboxSummary.Sent,
                        cycle.OutboxSummary.Retried,
                        cycle.OutboxSummary.Conflicts,
                        cycle.RosterSynced,
                        cycle.HeartbeatSent);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Maintenance cycle failed; service continues running.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
