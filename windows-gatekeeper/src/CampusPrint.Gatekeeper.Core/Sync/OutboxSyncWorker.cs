using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Engine;
using CampusPrint.Gatekeeper.Core.Models;
using CampusPrint.Gatekeeper.Core.Storage;

namespace CampusPrint.Gatekeeper.Core.Sync;

public sealed record SyncBatchSummary(int Attempted, int Sent, int Retried, int Conflicts);

public sealed class OutboxSyncWorker
{
    private readonly SqliteGatekeeperStore _store;
    private readonly ILinuxAccountingClient _client;
    private readonly IClock _clock;
    private readonly GatekeeperOptions _options;

    public OutboxSyncWorker(
        SqliteGatekeeperStore store,
        ILinuxAccountingClient client,
        IClock clock,
        GatekeeperOptions options)
    {
        _store = store;
        _client = client;
        _clock = clock;
        _options = options;
    }

    public async Task<bool> SyncRosterSnapshotAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var currentVersion = _store.GetCachedRosterVersion();
            var snapshot = await _client.FetchRosterSnapshotAsync(currentVersion, cancellationToken);
            if (!snapshot.Unchanged)
            {
                _store.ReplaceRosterSnapshot(snapshot.RosterVersion, _clock.UtcNow, snapshot.Entries);
            }
            return true;
        }
        catch (LinuxUnavailableException)
        {
            return false;
        }
    }

    public async Task<SyncBatchSummary> FlushOnceAsync(int maxBatch = 50, CancellationToken cancellationToken = default)
    {
        var now = _clock.UtcNow;
        var batch = _store.ClaimNextDueOutboxBatch(now, maxBatch);
        int sent = 0, retried = 0, conflicts = 0;

        foreach (var item in batch)
        {
            UsageEventPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<UsageEventPayload>(item.PayloadJson);
                if (payload is null)
                {
                    _store.MarkOutboxConflict(item.EventUid, "Deserialized payload_json was null");
                    conflicts++;
                    continue;
                }
            }
            catch (JsonException ex)
            {
                _store.MarkOutboxConflict(item.EventUid, $"Corrupt payload_json: {ex.Message}");
                conflicts++;
                continue;
            }

            try
            {
                await _client.PostUsageEventAsync(payload, cancellationToken);
                _store.MarkOutboxSent(item.EventUid, _clock.UtcNow);
                sent++;
            }
            catch (ConflictingDuplicateEventException ex)
            {
                _store.MarkOutboxConflict(item.EventUid, ex.Message);
                conflicts++;
            }
            catch (LinuxUnavailableException ex)
            {
                var exp = Math.Min(item.RetryCount, 6);
                var delay = TimeSpan.FromTicks(_options.DefaultSyncBackoffBase.Ticks * (1L << exp));
                if (delay > _options.MaxSyncBackoff)
                {
                    delay = _options.MaxSyncBackoff;
                }
                _store.MarkOutboxRetry(item.EventUid, _clock.UtcNow + delay, ex.Message);
                retried++;
            }
        }

        return new SyncBatchSummary(batch.Count, sent, retried, conflicts);
    }
}
