using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using CampusPrint.Gatekeeper.Core.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CampusPrint.Gatekeeper.Service;

public sealed class GatekeeperIpcHostedService : BackgroundService
{
    private readonly GatekeeperIpcDispatcher _dispatcher;
    private readonly GatekeeperServiceConfig _config;
    private readonly ILogger<GatekeeperIpcHostedService> _logger;

    public GatekeeperIpcHostedService(
        GatekeeperIpcDispatcher dispatcher,
        GatekeeperServiceConfig config,
        ILogger<GatekeeperIpcHostedService> logger)
    {
        _dispatcher = dispatcher;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var server = new NamedPipeIpcServer(
            _config.PipeName,
            _dispatcher,
            serverFactory: CreateAclProtectedPipe,
            onError: ex => _logger.LogWarning(ex, "Named pipe IPC connection error."));

        _logger.LogInformation(
            "Listening for kiosk UI IPC on Windows Named Pipe '{PipeName}' (Interactive console users + SYSTEM + Admins only).",
            _config.PipeName);

        await server.RunAsync(stoppingToken);
    }

    private static NamedPipeServerStream CreateAclProtectedPipe(string pipeName)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: NamedPipeIpcServer.MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            pipeSecurity: security);
    }
}
