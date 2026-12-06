using System.IO.Pipes;
using System.Text;

namespace CampusPrint.Gatekeeper.Core.Ipc;

/// <summary>
/// Cross-platform Named Pipe JSON-lines server delegating requests to GatekeeperIpcDispatcher.
/// On Windows, the host injects a PipeSecurity factory restricting access to SYSTEM, Administrators, and Interactive console users.
/// </summary>
public sealed class NamedPipeIpcServer
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly string _pipeName;
    private readonly GatekeeperIpcDispatcher _dispatcher;
    private readonly Func<string, NamedPipeServerStream> _serverFactory;
    private readonly Action<Exception>? _onError;

    public NamedPipeIpcServer(
        string pipeName,
        GatekeeperIpcDispatcher dispatcher,
        Func<string, NamedPipeServerStream>? serverFactory = null,
        Action<Exception>? onError = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));
        }

        _pipeName = pipeName;
        _dispatcher = dispatcher;
        _serverFactory = serverFactory ?? DefaultFactory;
        _onError = onError;
    }

    private static NamedPipeServerStream DefaultFactory(string name) =>
        new(
            name,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = _serverFactory(_pipeName);
                await server.WaitForConnectionAsync(cancellationToken);

                using var reader = new StreamReader(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                using var writer = new StreamWriter(server, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is not null)
                {
                    var responseJson = await _dispatcher.HandleJsonLineAsync(line, cancellationToken);
                    await writer.WriteLineAsync(responseJson.AsMemory(), cancellationToken);
                    await writer.FlushAsync(cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
            }
            finally
            {
                if (server is not null)
                {
                    await server.DisposeAsync();
                }
            }
        }
    }
}
