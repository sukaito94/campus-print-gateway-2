using System.Globalization;
using System.Text.Json;
using CampusPrint.Gatekeeper.Core.Models;
using Microsoft.Data.Sqlite;

namespace CampusPrint.Gatekeeper.Core.Storage;

public sealed class SqliteGatekeeperStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private readonly string _connectionString;

    public SqliteGatekeeperStore(string dbPath, bool pooling = true)
    {
        var fullPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = pooling
        }.ToString();
    }

    public static string FormatUtc(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseUtc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static string NormalizeCardUid(string raw) => raw.Trim().ToUpperInvariant();

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA foreign_keys = ON;
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;
            """;
        pragma.ExecuteNonQuery();
        return conn;
    }

    private static void ExecNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void InitializeSchema()
    {
        using var conn = OpenConnection();
        ExecNonQuery(conn, """
            CREATE TABLE IF NOT EXISTS cached_roster (
                card_uid TEXT PRIMARY KEY,
                student_id TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('ACTIVE', 'INACTIVE')),
                synced_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS roster_sync_state (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                roster_version INTEGER NOT NULL,
                synced_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS local_sessions (
                session_id TEXT PRIMARY KEY,
                station_id TEXT NOT NULL,
                student_id TEXT NOT NULL,
                card_uid TEXT NOT NULL,
                auth_mode TEXT NOT NULL CHECK (auth_mode IN ('ONLINE', 'OFFLINE_CACHE')),
                started_at_utc TEXT NOT NULL,
                last_activity_at_utc TEXT NOT NULL,
                expires_at_utc TEXT NOT NULL,
                closed_at_utc TEXT,
                close_reason TEXT
            );

            CREATE TABLE IF NOT EXISTS in_flight_jobs (
                printer_queue TEXT NOT NULL,
                windows_job_id INTEGER NOT NULL,
                event_uid TEXT NOT NULL UNIQUE,
                station_id TEXT NOT NULL,
                session_id TEXT NOT NULL,
                student_id TEXT NOT NULL,
                card_uid TEXT NOT NULL,
                auth_mode TEXT NOT NULL CHECK (auth_mode IN ('ONLINE', 'OFFLINE_CACHE')),
                count_source TEXT NOT NULL,
                raw_total_pages INTEGER,
                raw_pages_printed INTEGER,
                raw_dm_copies INTEGER,
                raw_event307_pages INTEGER,
                raw_duplex TEXT,
                raw_color_mode TEXT,
                raw_job_status TEXT NOT NULL,
                accepted_at_utc TEXT NOT NULL,
                observed_at_utc TEXT NOT NULL,
                PRIMARY KEY (printer_queue, windows_job_id)
            );

            CREATE TABLE IF NOT EXISTS outbox_events (
                event_uid TEXT PRIMARY KEY,
                station_id TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                state TEXT NOT NULL CHECK (state IN ('PENDING', 'SENDING', 'SENT', 'CONFLICT')),
                retry_count INTEGER NOT NULL DEFAULT 0,
                next_attempt_at_utc TEXT NOT NULL,
                last_error TEXT,
                created_at_utc TEXT NOT NULL,
                sent_at_utc TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_outbox_state_next
                ON outbox_events(state, next_attempt_at_utc);
            """);
    }

    public int GetCachedRosterVersion()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT roster_version FROM roster_sync_state WHERE id = 1;";
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? 0 : Convert.ToInt32(val, CultureInfo.InvariantCulture);
    }

    public void ReplaceRosterSnapshot(int version, DateTimeOffset syncedAtUtc, IReadOnlyList<RosterEntry> entries)
    {
        var syncedText = FormatUtc(syncedAtUtc);
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            ExecNonQuery(conn, "DELETE FROM cached_roster;");
            foreach (var entry in entries)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = """
                    INSERT INTO cached_roster(card_uid, student_id, status, synced_at_utc)
                    VALUES ($card_uid, $student_id, $status, $synced_at_utc);
                    """;
                ins.Parameters.AddWithValue("$card_uid", NormalizeCardUid(entry.CardUid));
                ins.Parameters.AddWithValue("$student_id", entry.StudentId.Trim());
                ins.Parameters.AddWithValue("$status", entry.Status.Trim().ToUpperInvariant());
                ins.Parameters.AddWithValue("$synced_at_utc", syncedText);
                ins.ExecuteNonQuery();
            }

            using var meta = conn.CreateCommand();
            meta.CommandText = """
                INSERT INTO roster_sync_state(id, roster_version, synced_at_utc)
                VALUES (1, $version, $synced_at_utc)
                ON CONFLICT(id) DO UPDATE SET
                    roster_version = excluded.roster_version,
                    synced_at_utc = excluded.synced_at_utc;
                """;
            meta.Parameters.AddWithValue("$version", version);
            meta.Parameters.AddWithValue("$synced_at_utc", syncedText);
            meta.ExecuteNonQuery();

            ExecNonQuery(conn, "COMMIT;");
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    public RosterEntry? LookupCachedCard(string cardUid)
    {
        var norm = NormalizeCardUid(cardUid);
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT student_id, card_uid, status FROM cached_roster WHERE card_uid = $card_uid;";
        cmd.Parameters.AddWithValue("$card_uid", norm);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return new RosterEntry(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2));
    }

    public void CreateSession(ActiveSession session)
    {
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO local_sessions(
                    session_id, station_id, student_id, card_uid, auth_mode,
                    started_at_utc, last_activity_at_utc, expires_at_utc, closed_at_utc, close_reason
                )
                VALUES (
                    $session_id, $station_id, $student_id, $card_uid, $auth_mode,
                    $started_at_utc, $last_activity_at_utc, $expires_at_utc, NULL, NULL
                );
                """;
            cmd.Parameters.AddWithValue("$session_id", session.SessionId);
            cmd.Parameters.AddWithValue("$station_id", session.StationId);
            cmd.Parameters.AddWithValue("$student_id", session.StudentId);
            cmd.Parameters.AddWithValue("$card_uid", NormalizeCardUid(session.CardUid));
            cmd.Parameters.AddWithValue("$auth_mode", session.AuthMode.ToWireString());
            cmd.Parameters.AddWithValue("$started_at_utc", FormatUtc(session.StartedAtUtc));
            cmd.Parameters.AddWithValue("$last_activity_at_utc", FormatUtc(session.LastActivityAtUtc));
            cmd.Parameters.AddWithValue("$expires_at_utc", FormatUtc(session.ExpiresAtUtc));
            cmd.ExecuteNonQuery();
            ExecNonQuery(conn, "COMMIT;");
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    public void UpdateSessionActivity(string sessionId, DateTimeOffset activityAtUtc)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE local_sessions
            SET last_activity_at_utc = $ts
            WHERE session_id = $sid AND closed_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("$ts", FormatUtc(activityAtUtc));
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    public void CloseSession(string sessionId, DateTimeOffset closedAtUtc, string reason)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE local_sessions
            SET closed_at_utc = $closed_at, close_reason = $reason
            WHERE session_id = $sid AND closed_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("$closed_at", FormatUtc(closedAtUtc));
        cmd.Parameters.AddWithValue("$reason", reason);
        cmd.Parameters.AddWithValue("$sid", sessionId);
        cmd.ExecuteNonQuery();
    }

    public TrackedJob? GetInFlightJob(string printerQueue, int windowsJobId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT event_uid, station_id, session_id, student_id, card_uid, auth_mode,
                   printer_queue, windows_job_id, count_source, raw_total_pages, raw_pages_printed,
                   raw_dm_copies, raw_event307_pages, raw_duplex, raw_color_mode, raw_job_status,
                   accepted_at_utc, observed_at_utc
            FROM in_flight_jobs
            WHERE printer_queue = $q AND windows_job_id = $jid;
            """;
        cmd.Parameters.AddWithValue("$q", printerQueue);
        cmd.Parameters.AddWithValue("$jid", windowsJobId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadTrackedJob(reader) : null;
    }

    public IReadOnlyList<TrackedJob> GetAllInFlightJobs()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT event_uid, station_id, session_id, student_id, card_uid, auth_mode,
                   printer_queue, windows_job_id, count_source, raw_total_pages, raw_pages_printed,
                   raw_dm_copies, raw_event307_pages, raw_duplex, raw_color_mode, raw_job_status,
                   accepted_at_utc, observed_at_utc
            FROM in_flight_jobs
            ORDER BY accepted_at_utc ASC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<TrackedJob>();
        while (reader.Read())
        {
            list.Add(ReadTrackedJob(reader));
        }

        return list;
    }

    public int CountInFlightJobs()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM in_flight_jobs;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public void InsertInFlightJob(TrackedJob job)
    {
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO in_flight_jobs(
                    printer_queue, windows_job_id, event_uid, station_id, session_id, student_id,
                    card_uid, auth_mode, count_source, raw_total_pages, raw_pages_printed,
                    raw_dm_copies, raw_event307_pages, raw_duplex, raw_color_mode, raw_job_status,
                    accepted_at_utc, observed_at_utc
                )
                VALUES (
                    $q, $jid, $event_uid, $station_id, $session_id, $student_id,
                    $card_uid, $auth_mode, $count_source, $raw_total_pages, $raw_pages_printed,
                    $raw_dm_copies, $raw_event307_pages, $raw_duplex, $raw_color_mode, $raw_job_status,
                    $accepted_at_utc, $observed_at_utc
                );
                """;
            cmd.Parameters.AddWithValue("$q", job.PrinterQueue);
            cmd.Parameters.AddWithValue("$jid", job.WindowsJobId);
            cmd.Parameters.AddWithValue("$event_uid", job.EventUid);
            cmd.Parameters.AddWithValue("$station_id", job.StationId);
            cmd.Parameters.AddWithValue("$session_id", job.SessionId);
            cmd.Parameters.AddWithValue("$student_id", job.StudentId);
            cmd.Parameters.AddWithValue("$card_uid", NormalizeCardUid(job.CardUid));
            cmd.Parameters.AddWithValue("$auth_mode", job.AuthMode.ToWireString());
            cmd.Parameters.AddWithValue("$count_source", job.Telemetry.CountSource);
            cmd.Parameters.AddWithValue("$raw_total_pages", (object?)job.Telemetry.RawTotalPages ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_pages_printed", (object?)job.Telemetry.RawPagesPrinted ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_dm_copies", (object?)job.Telemetry.RawDmCopies ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_event307_pages", (object?)job.Telemetry.RawEvent307Pages ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_duplex", (object?)job.Telemetry.RawDuplex ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_color_mode", (object?)job.Telemetry.RawColorMode ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw_job_status", job.Telemetry.RawJobStatus);
            cmd.Parameters.AddWithValue("$accepted_at_utc", FormatUtc(job.AcceptedAtUtc));
            cmd.Parameters.AddWithValue("$observed_at_utc", FormatUtc(job.Telemetry.ObservedAtUtc));
            cmd.ExecuteNonQuery();
            ExecNonQuery(conn, "COMMIT;");
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    /// <summary>
    /// Updates ONLY telemetry columns on an already-bound job.
    /// Immutable bindings (event_uid, session_id, student_id, card_uid, auth_mode) never change.
    /// </summary>
    public void UpdateInFlightTelemetry(string printerQueue, int windowsJobId, RawJobTelemetry telemetry)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE in_flight_jobs
            SET count_source = $count_source,
                raw_total_pages = COALESCE($raw_total_pages, raw_total_pages),
                raw_pages_printed = COALESCE($raw_pages_printed, raw_pages_printed),
                raw_dm_copies = COALESCE($raw_dm_copies, raw_dm_copies),
                raw_event307_pages = COALESCE($raw_event307_pages, raw_event307_pages),
                raw_duplex = COALESCE($raw_duplex, raw_duplex),
                raw_color_mode = COALESCE($raw_color_mode, raw_color_mode),
                raw_job_status = $raw_job_status,
                observed_at_utc = $observed_at_utc
            WHERE printer_queue = $q AND windows_job_id = $jid;
            """;
        cmd.Parameters.AddWithValue("$q", printerQueue);
        cmd.Parameters.AddWithValue("$jid", windowsJobId);
        cmd.Parameters.AddWithValue("$count_source", telemetry.CountSource);
        cmd.Parameters.AddWithValue("$raw_total_pages", (object?)telemetry.RawTotalPages ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_pages_printed", (object?)telemetry.RawPagesPrinted ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_dm_copies", (object?)telemetry.RawDmCopies ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_event307_pages", (object?)telemetry.RawEvent307Pages ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_duplex", (object?)telemetry.RawDuplex ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_color_mode", (object?)telemetry.RawColorMode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$raw_job_status", telemetry.RawJobStatus);
        cmd.Parameters.AddWithValue("$observed_at_utc", FormatUtc(telemetry.ObservedAtUtc));
        cmd.ExecuteNonQuery();
    }

    public string? CompleteJobToOutbox(
        string printerQueue,
        int windowsJobId,
        RawJobTelemetry finalTelemetry,
        DateTimeOffset nowUtc)
    {
        var nowText = FormatUtc(nowUtc);
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            TrackedJob? bound;
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = """
                    SELECT event_uid, station_id, session_id, student_id, card_uid, auth_mode,
                           printer_queue, windows_job_id, count_source, raw_total_pages, raw_pages_printed,
                           raw_dm_copies, raw_event307_pages, raw_duplex, raw_color_mode, raw_job_status,
                           accepted_at_utc, observed_at_utc
                    FROM in_flight_jobs
                    WHERE printer_queue = $q AND windows_job_id = $jid;
                    """;
                sel.Parameters.AddWithValue("$q", printerQueue);
                sel.Parameters.AddWithValue("$jid", windowsJobId);
                using var reader = sel.ExecuteReader();
                bound = reader.Read() ? ReadTrackedJob(reader) : null;
            }

            if (bound is null)
            {
                ExecNonQuery(conn, "COMMIT;");
                return null;
            }

            var payload = new UsageEventPayload(
                EventUid: bound.EventUid,
                StationId: bound.StationId,
                SessionId: bound.SessionId,
                StudentId: bound.StudentId,
                CardUid: bound.CardUid,
                AuthMode: bound.AuthMode.ToWireString(),
                PrinterQueue: bound.PrinterQueue,
                WindowsJobId: bound.WindowsJobId,
                CountSource: finalTelemetry.CountSource,
                RawTotalPages: finalTelemetry.RawTotalPages ?? bound.Telemetry.RawTotalPages,
                RawPagesPrinted: finalTelemetry.RawPagesPrinted ?? bound.Telemetry.RawPagesPrinted,
                RawDmCopies: finalTelemetry.RawDmCopies ?? bound.Telemetry.RawDmCopies,
                RawEvent307Pages: finalTelemetry.RawEvent307Pages ?? bound.Telemetry.RawEvent307Pages,
                RawDuplex: finalTelemetry.RawDuplex ?? bound.Telemetry.RawDuplex,
                RawColorMode: finalTelemetry.RawColorMode ?? bound.Telemetry.RawColorMode,
                RawJobStatus: finalTelemetry.RawJobStatus,
                JobAcceptedAt: bound.AcceptedAtUtc,
                JobObservedAt: finalTelemetry.ObservedAtUtc);

            var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);

            using (var ins = conn.CreateCommand())
            {
                ins.CommandText = """
                    INSERT INTO outbox_events(
                        event_uid, station_id, payload_json, state, retry_count,
                        next_attempt_at_utc, last_error, created_at_utc, sent_at_utc
                    )
                    VALUES (
                        $event_uid, $station_id, $payload_json, 'PENDING', 0,
                        $now_utc, NULL, $now_utc, NULL
                    );
                    """;
                ins.Parameters.AddWithValue("$event_uid", bound.EventUid);
                ins.Parameters.AddWithValue("$station_id", bound.StationId);
                ins.Parameters.AddWithValue("$payload_json", payloadJson);
                ins.Parameters.AddWithValue("$now_utc", nowText);
                ins.ExecuteNonQuery();
            }

            using (var del = conn.CreateCommand())
            {
                del.CommandText = "DELETE FROM in_flight_jobs WHERE printer_queue = $q AND windows_job_id = $jid;";
                del.Parameters.AddWithValue("$q", printerQueue);
                del.Parameters.AddWithValue("$jid", windowsJobId);
                del.ExecuteNonQuery();
            }

            ExecNonQuery(conn, "COMMIT;");
            return bound.EventUid;
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    public RecoverySummary RecoverOnStartup(DateTimeOffset nowUtc)
    {
        var nowText = FormatUtc(nowUtc);
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            int closedSessions;
            using (var closeCmd = conn.CreateCommand())
            {
                closeCmd.CommandText = """
                    UPDATE local_sessions
                    SET closed_at_utc = $now_utc, close_reason = 'SERVICE_RESTART_RECOVERY'
                    WHERE closed_at_utc IS NULL;
                    """;
                closeCmd.Parameters.AddWithValue("$now_utc", nowText);
                closedSessions = closeCmd.ExecuteNonQuery();
            }

            var orphanedCount = PromoteInFlightJobsToOutbox(conn, nowUtc, "INTERRUPTED_BY_RESTART", "+RESTART_RECOVERY");

            int resetSending;
            using (var resetCmd = conn.CreateCommand())
            {
                resetCmd.CommandText = """
                    UPDATE outbox_events
                    SET state = 'PENDING', next_attempt_at_utc = $now_utc
                    WHERE state = 'SENDING';
                    """;
                resetCmd.Parameters.AddWithValue("$now_utc", nowText);
                resetSending = resetCmd.ExecuteNonQuery();
            }

            ExecNonQuery(conn, "COMMIT;");
            return new RecoverySummary(closedSessions, orphanedCount, resetSending);
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    /// <summary>
    /// Moves every in-flight job to the outbox with the given abnormal status, preserving its EventUid
    /// and immutable bindings, so Linux routes it to EXCEPTION_REVIEW. Returns the number of jobs moved.
    /// </summary>
    public int AbandonInFlightJobsToOutbox(DateTimeOffset nowUtc, string rawJobStatus, string countSourceSuffix)
    {
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            var moved = PromoteInFlightJobsToOutbox(conn, nowUtc, rawJobStatus, countSourceSuffix);
            ExecNonQuery(conn, "COMMIT;");
            return moved;
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    /// <summary>Latest telemetry timestamp across in-flight jobs (null when none are in flight).</summary>
    public DateTimeOffset? GetLatestInFlightObservedAt()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT MAX(observed_at_utc) FROM in_flight_jobs;";
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? null : ParseUtc(Convert.ToString(val, CultureInfo.InvariantCulture)!);
    }

    private static int PromoteInFlightJobsToOutbox(
        SqliteConnection conn,
        DateTimeOffset nowUtc,
        string rawJobStatus,
        string countSourceSuffix)
    {
        var nowText = FormatUtc(nowUtc);
        var orphaned = new List<TrackedJob>();
        using (var selCmd = conn.CreateCommand())
        {
            selCmd.CommandText = """
                SELECT event_uid, station_id, session_id, student_id, card_uid, auth_mode,
                       printer_queue, windows_job_id, count_source, raw_total_pages, raw_pages_printed,
                       raw_dm_copies, raw_event307_pages, raw_duplex, raw_color_mode, raw_job_status,
                       accepted_at_utc, observed_at_utc
                FROM in_flight_jobs;
                """;
            using var reader = selCmd.ExecuteReader();
            while (reader.Read())
            {
                orphaned.Add(ReadTrackedJob(reader));
            }
        }

        foreach (var job in orphaned)
        {
            var countSource = job.Telemetry.CountSource.EndsWith(countSourceSuffix, StringComparison.Ordinal)
                ? job.Telemetry.CountSource
                : $"{job.Telemetry.CountSource}{countSourceSuffix}";

            var payload = new UsageEventPayload(
                EventUid: job.EventUid,
                StationId: job.StationId,
                SessionId: job.SessionId,
                StudentId: job.StudentId,
                CardUid: job.CardUid,
                AuthMode: job.AuthMode.ToWireString(),
                PrinterQueue: job.PrinterQueue,
                WindowsJobId: job.WindowsJobId,
                CountSource: countSource,
                RawTotalPages: job.Telemetry.RawTotalPages,
                RawPagesPrinted: job.Telemetry.RawPagesPrinted,
                RawDmCopies: job.Telemetry.RawDmCopies,
                RawEvent307Pages: job.Telemetry.RawEvent307Pages,
                RawDuplex: job.Telemetry.RawDuplex,
                RawColorMode: job.Telemetry.RawColorMode,
                RawJobStatus: rawJobStatus,
                JobAcceptedAt: job.AcceptedAtUtc,
                JobObservedAt: nowUtc);

            var payloadJson = JsonSerializer.Serialize(payload, JsonOptions);

            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT OR IGNORE INTO outbox_events(
                    event_uid, station_id, payload_json, state, retry_count,
                    next_attempt_at_utc, last_error, created_at_utc, sent_at_utc
                )
                VALUES (
                    $event_uid, $station_id, $payload_json, 'PENDING', 0,
                    $now_utc, NULL, $now_utc, NULL
                );
                """;
            ins.Parameters.AddWithValue("$event_uid", job.EventUid);
            ins.Parameters.AddWithValue("$station_id", job.StationId);
            ins.Parameters.AddWithValue("$payload_json", payloadJson);
            ins.Parameters.AddWithValue("$now_utc", nowText);
            ins.ExecuteNonQuery();
        }

        if (orphaned.Count > 0)
        {
            ExecNonQuery(conn, "DELETE FROM in_flight_jobs;");
        }

        return orphaned.Count;
    }

    public IReadOnlyList<OutboxRecord> ClaimNextDueOutboxBatch(DateTimeOffset nowUtc, int limit = 50)
    {
        var nowText = FormatUtc(nowUtc);
        using var conn = OpenConnection();
        ExecNonQuery(conn, "BEGIN IMMEDIATE;");
        try
        {
            var claimed = new List<OutboxRecord>();
            using (var sel = conn.CreateCommand())
            {
                sel.CommandText = """
                    SELECT event_uid, station_id, payload_json, state, retry_count,
                           next_attempt_at_utc, last_error, created_at_utc, sent_at_utc
                    FROM outbox_events
                    WHERE state = 'PENDING' AND next_attempt_at_utc <= $now_utc
                    ORDER BY created_at_utc ASC
                    LIMIT $limit;
                    """;
                sel.Parameters.AddWithValue("$now_utc", nowText);
                sel.Parameters.AddWithValue("$limit", limit);
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                {
                    claimed.Add(ReadOutboxRecord(reader));
                }
            }

            foreach (var rec in claimed)
            {
                using var upd = conn.CreateCommand();
                upd.CommandText = "UPDATE outbox_events SET state = 'SENDING' WHERE event_uid = $uid;";
                upd.Parameters.AddWithValue("$uid", rec.EventUid);
                upd.ExecuteNonQuery();
            }

            ExecNonQuery(conn, "COMMIT;");
            return claimed.Select(r => r with { State = "SENDING" }).ToList();
        }
        catch
        {
            ExecNonQuery(conn, "ROLLBACK;");
            throw;
        }
    }

    public void MarkOutboxSent(string eventUid, DateTimeOffset sentAtUtc)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE outbox_events
            SET state = 'SENT', sent_at_utc = $sent_at, last_error = NULL
            WHERE event_uid = $uid;
            """;
        cmd.Parameters.AddWithValue("$sent_at", FormatUtc(sentAtUtc));
        cmd.Parameters.AddWithValue("$uid", eventUid);
        cmd.ExecuteNonQuery();
    }

    public void MarkOutboxConflict(string eventUid, string error)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE outbox_events
            SET state = 'CONFLICT', last_error = $err
            WHERE event_uid = $uid;
            """;
        cmd.Parameters.AddWithValue("$err", error);
        cmd.Parameters.AddWithValue("$uid", eventUid);
        cmd.ExecuteNonQuery();
    }

    public void MarkOutboxRetry(string eventUid, DateTimeOffset nextAttemptAtUtc, string error)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE outbox_events
            SET state = 'PENDING',
                retry_count = retry_count + 1,
                next_attempt_at_utc = $next_at,
                last_error = $err
            WHERE event_uid = $uid;
            """;
        cmd.Parameters.AddWithValue("$next_at", FormatUtc(nextAttemptAtUtc));
        cmd.Parameters.AddWithValue("$err", error);
        cmd.Parameters.AddWithValue("$uid", eventUid);
        cmd.ExecuteNonQuery();
    }

    public int CountPendingOutbox()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM outbox_events WHERE state IN ('PENDING', 'SENDING');";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public IReadOnlyList<OutboxRecord> GetAllOutboxRecords()
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT event_uid, station_id, payload_json, state, retry_count,
                   next_attempt_at_utc, last_error, created_at_utc, sent_at_utc
            FROM outbox_events
            ORDER BY created_at_utc ASC;
            """;
        using var reader = cmd.ExecuteReader();
        var list = new List<OutboxRecord>();
        while (reader.Read())
        {
            list.Add(ReadOutboxRecord(reader));
        }

        return list;
    }

    public void ForceOutboxStateForTest(string eventUid, string state)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE outbox_events SET state = $state WHERE event_uid = $uid;";
        cmd.Parameters.AddWithValue("$state", state);
        cmd.Parameters.AddWithValue("$uid", eventUid);
        cmd.ExecuteNonQuery();
    }

    public string? GetSessionCloseReason(string sessionId)
    {
        using var conn = OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT close_reason FROM local_sessions WHERE session_id = $sid;";
        cmd.Parameters.AddWithValue("$sid", sessionId);
        var val = cmd.ExecuteScalar();
        return val is null or DBNull ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
    }

    private static TrackedJob ReadTrackedJob(SqliteDataReader reader) => new()
    {
        EventUid = reader.GetString(0),
        StationId = reader.GetString(1),
        SessionId = reader.GetString(2),
        StudentId = reader.GetString(3),
        CardUid = reader.GetString(4),
        AuthMode = AuthModeExtensions.ParseWireString(reader.GetString(5)),
        PrinterQueue = reader.GetString(6),
        WindowsJobId = reader.GetInt32(7),
        Telemetry = new RawJobTelemetry
        {
            CountSource = reader.GetString(8),
            RawTotalPages = reader.IsDBNull(9) ? null : reader.GetInt32(9),
            RawPagesPrinted = reader.IsDBNull(10) ? null : reader.GetInt32(10),
            RawDmCopies = reader.IsDBNull(11) ? null : reader.GetInt32(11),
            RawEvent307Pages = reader.IsDBNull(12) ? null : reader.GetInt32(12),
            RawDuplex = reader.IsDBNull(13) ? null : reader.GetString(13),
            RawColorMode = reader.IsDBNull(14) ? null : reader.GetString(14),
            RawJobStatus = reader.GetString(15),
            ObservedAtUtc = ParseUtc(reader.GetString(17))
        },
        AcceptedAtUtc = ParseUtc(reader.GetString(16))
    };

    private static OutboxRecord ReadOutboxRecord(SqliteDataReader reader) => new(
        EventUid: reader.GetString(0),
        StationId: reader.GetString(1),
        PayloadJson: reader.GetString(2),
        State: reader.GetString(3),
        RetryCount: reader.GetInt32(4),
        NextAttemptAtUtc: ParseUtc(reader.GetString(5)),
        LastError: reader.IsDBNull(6) ? null : reader.GetString(6),
        CreatedAtUtc: ParseUtc(reader.GetString(7)),
        SentAtUtc: reader.IsDBNull(8) ? null : ParseUtc(reader.GetString(8)));
}
