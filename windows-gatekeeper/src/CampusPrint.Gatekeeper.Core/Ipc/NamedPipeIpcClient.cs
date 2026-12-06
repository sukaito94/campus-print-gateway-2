using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace CampusPrint.Gatekeeper.Core.Ipc;

/// <summary>
/// Cross-platform Named Pipe JSON-lines client used by Kiosk UI and integration tests.
/// </summary>
public static class NamedPipeIpcClient
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    public static async Task<GatekeeperIpcResponse> SendAsync(
        string pipeName,
        GatekeeperIpcRequest request,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var connectTimeoutMs = (int)Math.Max(100, (timeout ?? TimeSpan.FromSeconds(5)).TotalMilliseconds);

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(connectTimeoutMs, cancellationToken);

        using var writer = new StreamWriter(client, Utf8NoBom, bufferSize: 4096, leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(client, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        var payload = JsonSerializer.Serialize(request);
        await writer.WriteLineAsync(payload.AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);

        var responseLine = await reader.ReadLineAsync(cancellationToken)
            ?? throw new IOException("Named pipe closed without returning an IPC response.");

        return JsonSerializer.Deserialize<GatekeeperIpcResponse>(responseLine)
            ?? throw new InvalidDataException("IPC response JSON deserialized to null.");
    }
}
