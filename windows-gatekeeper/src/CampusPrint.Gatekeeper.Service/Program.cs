using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Ipc;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;
using CampusPrint.Gatekeeper.Core.Sync;
using CampusPrint.Gatekeeper.Service;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options =>
{
    options.ServiceName = "CampusPrintGatekeeper";
});

var config = new GatekeeperServiceConfig();
builder.Configuration.GetSection(GatekeeperServiceConfig.SectionName).Bind(config);
builder.Services.AddSingleton(config);

builder.Services.AddSingleton<IClock, SystemClock>();
builder.Services.AddSingleton(new GatekeeperOptions
{
    StationId = config.StationId,
    IdleTimeout = TimeSpan.FromSeconds(Math.Max(5, config.IdleTimeoutSeconds)),
    MaxSessionTtl = TimeSpan.FromSeconds(Math.Max(15, config.MaxSessionTtlSeconds)),
    DefaultSyncBackoffBase = TimeSpan.FromSeconds(5),
    MaxSyncBackoff = TimeSpan.FromMinutes(5),
    DrainStallTimeout = TimeSpan.FromMinutes(Math.Max(1, config.DrainStallTimeoutMinutes)),
    MaxFailedUnlockAttempts = Math.Max(0, config.MaxFailedUnlockAttempts),
    FailedUnlockCooldown = TimeSpan.FromSeconds(Math.Max(0, config.FailedUnlockCooldownSeconds))
});

builder.Services.AddSingleton(sp =>
{
    var store = new SqliteGatekeeperStore(config.LocalDbPath);
    store.InitializeSchema();
    return store;
});

builder.Services.AddSingleton<IPrinterGateController>(sp =>
{
    var logger = sp.GetRequiredService<ILogger<DryRunNoOpPrinterGateController>>();
    return new DryRunNoOpPrinterGateController(msg => logger.LogInformation("{Msg}", msg));
});

builder.Services.AddSingleton<ILinuxAccountingClient>(_ =>
{
    var apiKey = config.ResolveApiKey();
    var httpClient = new HttpClient
    {
        BaseAddress = new Uri(config.LinuxBaseUrl.TrimEnd('/')),
        Timeout = TimeSpan.FromSeconds(10)
    };
    return new HttpLinuxAccountingClient(httpClient, config.StationId, apiKey);
});

builder.Services.AddSingleton<GatekeeperEngine>();
builder.Services.AddSingleton<OutboxSyncWorker>();
builder.Services.AddSingleton(sp => new GatekeeperWorkerCoordinator(
    sp.GetRequiredService<GatekeeperEngine>(),
    sp.GetRequiredService<OutboxSyncWorker>(),
    sp.GetRequiredService<SqliteGatekeeperStore>(),
    sp.GetRequiredService<ILinuxAccountingClient>(),
    sp.GetRequiredService<IClock>(),
    sp.GetRequiredService<GatekeeperOptions>(),
    rosterSyncInterval: TimeSpan.FromSeconds(Math.Max(30, config.RosterSyncIntervalSeconds)),
    heartbeatInterval: TimeSpan.FromSeconds(Math.Max(10, config.HeartbeatIntervalSeconds))));
builder.Services.AddSingleton<GatekeeperIpcDispatcher>();

builder.Services.AddHostedService<GatekeeperMaintenanceHostedService>();
builder.Services.AddHostedService<GatekeeperIpcHostedService>();

var host = builder.Build();
host.Run();
