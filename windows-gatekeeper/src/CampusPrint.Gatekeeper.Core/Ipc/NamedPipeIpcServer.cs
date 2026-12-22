using System.IO.Pipes;
using System.Text;

namespace CampusPrint.Gatekeeper.Core.Ipc;

/// <summary>
/// Cross-platform Named Pipe JSON-lines server delegating requests to GatekeeperIpcDispatcher.
/// On Windows, the host injects a PipeSecurity factory restricting access to SYSTEM, Administrators, and Interactive console users.
/// Each connection is served on its own task while the next pipe instance is already listening, and a
/// request line must arrive within <c>requestReadTimeout</c>, so an idle or flooding client cannot block
/// the kiosk UI's unlock / lock requests.
/// </summary>
public sealed class NamedPipeIpcServer
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    /// <summary>Pipe instances (listening + connected). Must match maxNumberOfServerInstances of the factory.</summary>
    public const int MaxServerInstances = 4;

    /// <summary>Largest accepted request line; real requests are well under 1 KB.</summary>
    public const int MaxRequestChars = 8192;

    private readonly string _pipeName;
    private readonly GatekeeperIpcDispatcher _dispatcher;
    private readonly Func<string, NamedPipeServerStream> _serverFactory;
    private readonly Action<Exception>? _onError;
    private readonly TimeSpan _requestReadTimeout;

    public NamedPipeIpcServer(
        string pipeName,
        GatekeeperIpcDispatcher dispatcher,
        Func<string, NamedPipeServerStream>? serverFactory = null,
        Action<Exception>? onError = null,
        TimeSpan? requestReadTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
        {
            throw new ArgumentException("Pipe name must not be empty.", nameof(pipeName));
        }

        _pipeName = pipeName;
        _dispatcher = dispatcher;
        _serverFactory = serverFactory ?? DefaultFactory;
        _onError = onError;
        _requestReadTimeout = requestReadTimeout ?? TimeSpan.FromSeconds(5);
    }

    private static NamedPipeServerStream DefaultFactory(string name) =>
        new(
            name,
            PipeDirection.InOut,
            maxNumberOfServerInstances: MaxServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(MaxServerInstances, MaxServerInstances);
        var handlers = new List<Task>();

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await slots.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            NamedPipeServerStream? server = null;
            try
            {
                server = _serverFactory(_pipeName);
                await server.WaitForConnectionAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (server is not null)
                {
                    await server.DisposeAsync();
                }
                slots.Release();
                break;
            }
            catch (Exception ex)
            {
                _onError?.Invoke(ex);
                if (server is not null)
                {
                    await server.DisposeAsync();
                }
                slots.Release();

                try
                {
                    await Task.Delay(100, cancellationToken); // avoid a hot loop if instance creation keeps failing
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                continue;
            }

            var connected = server;
            handlers.RemoveAll(t => t.IsCompleted);
            handlers.Add(Task.Run(async () =>
            {
                try
                {
                    await HandleClientAsync(connected, cancellationToken);
                }
                finally
                {
                    await connected.DisposeAsync();
                    slots.Release();
                }
            }, CancellationToken.None));
        }

        try
        {
            await Task.WhenAll(handlers);
        }
        catch
        {
            // Handler errors were already reported through _onError.
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        try
        {
            using var reader = new StreamReader(server, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var writer = new StreamWriter(server, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };

            string? line;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                readCts.CancelAfter(_requestReadTimeout);
                try
                {
                    line = await ReadBoundedLineAsync(reader, MaxRequestChars, readCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"IPC client did not send a complete request within {_requestReadTimeout.TotalSeconds:0.###}s.");
                }
            }

            // Dispatch with the service token only: cancelling half-way through an unlock could leave
            // a session persisted without the in-memory state matching it.
            if (line is not null)
            {
                var responseJson = await _dispatcher.HandleJsonLineAsync(line, cancellationToken);
                await writer.WriteLineAsync(responseJson.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Service stopping.
        }
        catch (Exception ex)
        {
            _onError?.Invoke(ex);
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(StreamReader reader, int maxChars, CancellationToken cancellationToken)
    {
        var sb = new StringBuilder();
        var buffer = new char[1];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, 1), cancellationToken);
            if (read == 0)
            {
                return sb.Length == 0 ? null : sb.ToString();
            }

            var c = buffer[0];
            if (c == '\n')
            {
                return sb.ToString().TrimEnd('\r');
            }

            if (sb.Length >= maxChars)
            {
                throw new InvalidDataException($"IPC request exceeds {maxChars} characters.");
            }

            sb.Append(c);
        }
    }
}
