using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Models;

namespace CampusPrint.Gatekeeper.Core.Sync;

public sealed class HttpLinuxAccountingClient : ILinuxAccountingClient
{
    private readonly HttpClient _http;

    public HttpLinuxAccountingClient(HttpClient httpClient, string stationId, string apiKey)
    {
        _http = httpClient;
        _http.DefaultRequestHeaders.Remove("X-Station-Id");
        _http.DefaultRequestHeaders.Add("X-Station-Id", stationId);
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    public async Task<AuthorizeResponse> AuthorizeAsync(
        string stationId,
        string cardUid,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(
                "/api/v1/sessions/authorize",
                new AuthorizeRequest(stationId, cardUid),
                cancellationToken);

            await EnsureAcceptedAsync(resp, cancellationToken);
            var body = await resp.Content.ReadFromJsonAsync<AuthorizeResponse>(cancellationToken: cancellationToken);
            return body ?? throw new LinuxUnavailableException("Empty authorize response body");
        }
        catch (HttpRequestException ex)
        {
            throw new LinuxUnavailableException("Linux accounting server unreachable", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LinuxUnavailableException("Linux authorize request timed out", ex);
        }
        catch (JsonException ex)
        {
            throw new LinuxUnavailableException("Invalid JSON response from Linux server", ex);
        }
    }

    public async Task<RosterSnapshotResponse> FetchRosterSnapshotAsync(
        int? sinceVersion = null,
        CancellationToken cancellationToken = default)
    {
        var uri = sinceVersion.HasValue
            ? $"/api/v1/roster/snapshot?since_version={sinceVersion.Value}"
            : "/api/v1/roster/snapshot";

        try
        {
            using var resp = await _http.GetAsync(uri, cancellationToken);
            await EnsureAcceptedAsync(resp, cancellationToken);
            var body = await resp.Content.ReadFromJsonAsync<RosterSnapshotResponse>(cancellationToken: cancellationToken);
            return body ?? throw new LinuxUnavailableException("Empty roster snapshot body");
        }
        catch (HttpRequestException ex)
        {
            throw new LinuxUnavailableException("Linux accounting server unreachable", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LinuxUnavailableException("Linux roster snapshot request timed out", ex);
        }
        catch (JsonException ex)
        {
            throw new LinuxUnavailableException("Invalid JSON response from Linux server", ex);
        }
    }

    public async Task<UsageEventAck> PostUsageEventAsync(
        UsageEventPayload payload,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync("/api/v1/usage-events", payload, cancellationToken);
            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                var conflictBody = await resp.Content.ReadAsStringAsync(cancellationToken);
                throw new ConflictingDuplicateEventException(
                    $"Linux reported 409 conflict for event {payload.EventUid}: {conflictBody}");
            }

            await EnsureAcceptedAsync(resp, cancellationToken);
            var ack = await resp.Content.ReadFromJsonAsync<UsageEventAck>(cancellationToken: cancellationToken);
            return ack ?? throw new LinuxUnavailableException("Empty usage-event ack body");
        }
        catch (HttpRequestException ex)
        {
            throw new LinuxUnavailableException("Linux accounting server unreachable", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LinuxUnavailableException("Linux usage-event request timed out", ex);
        }
        catch (JsonException ex)
        {
            throw new LinuxUnavailableException("Invalid JSON response from Linux server", ex);
        }
    }

    public async Task<HeartbeatAck> SendHeartbeatAsync(
        HeartbeatPayload payload,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync("/api/v1/stations/heartbeat", payload, cancellationToken);
            await EnsureAcceptedAsync(resp, cancellationToken);
            var ack = await resp.Content.ReadFromJsonAsync<HeartbeatAck>(cancellationToken: cancellationToken);
            return ack ?? throw new LinuxUnavailableException("Empty heartbeat ack body");
        }
        catch (HttpRequestException ex)
        {
            throw new LinuxUnavailableException("Linux accounting server unreachable", ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new LinuxUnavailableException("Linux heartbeat request timed out", ex);
        }
        catch (JsonException ex)
        {
            throw new LinuxUnavailableException("Invalid JSON response from Linux server", ex);
        }
    }

    /// <summary>
    /// 5xx / 408 / 429 mean "try again later" (treated as offline). Any other non-success status means
    /// Linux answered and refused; that must surface as <see cref="LinuxRequestRejectedException"/>
    /// instead of being mistaken for an outage (which would enable the offline roster fallback).
    /// </summary>
    private static async Task EnsureAcceptedAsync(HttpResponseMessage resp, CancellationToken cancellationToken)
    {
        var code = (int)resp.StatusCode;
        if (resp.IsSuccessStatusCode)
        {
            return;
        }

        if (code >= 500 || code == 408 || code == 429)
        {
            throw new LinuxUnavailableException($"Linux server returned {code}");
        }

        var body = await resp.Content.ReadAsStringAsync(cancellationToken);
        if (body.Length > 500)
        {
            body = body[..500];
        }

        throw new LinuxRequestRejectedException(code, $"Linux server rejected request with HTTP {code}: {body}");
    }
}
