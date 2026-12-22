-- SQLite ledger schema for Campus Print Accounting (Windows Gatekeeper + Linux Accounting Core)
-- Always set PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL; PRAGMA busy_timeout = 5000; on every connection.

CREATE TABLE IF NOT EXISTS roster_meta (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    version INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS students (
    student_id TEXT PRIMARY KEY,
    status TEXT NOT NULL CHECK (status IN ('ACTIVE', 'INACTIVE')),
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS student_cards (
    card_mapping_id INTEGER PRIMARY KEY AUTOINCREMENT,
    student_id TEXT NOT NULL REFERENCES students(student_id),
    card_uid TEXT NOT NULL,
    is_active INTEGER NOT NULL CHECK (is_active IN (0, 1)),
    assigned_at TEXT NOT NULL,
    revoked_at TEXT
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_student_cards_active_uid
    ON student_cards(card_uid)
    WHERE is_active = 1;

CREATE UNIQUE INDEX IF NOT EXISTS idx_student_cards_active_student
    ON student_cards(student_id)
    WHERE is_active = 1;

CREATE TABLE IF NOT EXISTS stations (
    station_id TEXT PRIMARY KEY,
    display_name TEXT NOT NULL,
    api_key_salt TEXT NOT NULL,
    api_key_hash TEXT NOT NULL,
    is_active INTEGER NOT NULL DEFAULT 1 CHECK (is_active IN (0, 1)),
    last_seen_at TEXT,
    last_state TEXT,
    pending_outbox_count INTEGER,
    created_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS periods (
    period_id TEXT PRIMARY KEY,
    starts_at TEXT NOT NULL,
    ends_at TEXT NOT NULL,
    CHECK (starts_at < ends_at)
);

CREATE TABLE IF NOT EXISTS allowances (
    period_id TEXT NOT NULL REFERENCES periods(period_id),
    student_id TEXT NOT NULL REFERENCES students(student_id),
    units INTEGER NOT NULL CHECK (units >= 0),
    updated_at TEXT NOT NULL,
    PRIMARY KEY (period_id, student_id)
);

-- Raw telemetry from Windows stations.
-- NOTE: student_id is intentionally NOT a hard FK so offline catch-up events for an unexpected
-- student ID are never lost and instead get routed to EXCEPTION_REVIEW + exceptions.
-- NOTE: No document title, filename, spool file, or spool hash columns exist here.
CREATE TABLE IF NOT EXISTS raw_print_events (
    event_uid TEXT PRIMARY KEY,
    payload_sha256 TEXT NOT NULL,
    station_id TEXT NOT NULL REFERENCES stations(station_id),
    session_id TEXT NOT NULL,
    student_id TEXT NOT NULL,
    card_uid TEXT NOT NULL,
    auth_mode TEXT NOT NULL CHECK (auth_mode IN ('ONLINE', 'OFFLINE_CACHE')),
    printer_queue TEXT NOT NULL,
    windows_job_id INTEGER NOT NULL,
    count_source TEXT NOT NULL,
    raw_total_pages INTEGER CHECK (raw_total_pages IS NULL OR raw_total_pages >= 0),
    raw_pages_printed INTEGER CHECK (raw_pages_printed IS NULL OR raw_pages_printed >= 0),
    raw_dm_copies INTEGER CHECK (raw_dm_copies IS NULL OR raw_dm_copies >= 0),
    raw_event307_pages INTEGER CHECK (raw_event307_pages IS NULL OR raw_event307_pages >= 0),
    raw_duplex TEXT,
    raw_color_mode TEXT,
    raw_job_status TEXT NOT NULL,
    job_accepted_at TEXT NOT NULL,
    job_observed_at TEXT NOT NULL,
    received_at TEXT NOT NULL,
    verification_status TEXT NOT NULL CHECK (
        verification_status IN (
            'PENDING_VERIFICATION',
            'VERIFIED_POSTED',
            'EXCEPTION_REVIEW',
            'REJECTED'
        )
    )
);

CREATE INDEX IF NOT EXISTS idx_raw_events_student_accepted
    ON raw_print_events(student_id, job_accepted_at);

CREATE INDEX IF NOT EXISTS idx_raw_events_verification_status
    ON raw_print_events(verification_status);

-- Only explicitly verified charges enter confirmed_charges and affect confirmed balances.
CREATE TABLE IF NOT EXISTS confirmed_charges (
    charge_id INTEGER PRIMARY KEY AUTOINCREMENT,
    event_uid TEXT NOT NULL UNIQUE REFERENCES raw_print_events(event_uid),
    period_id TEXT NOT NULL REFERENCES periods(period_id),
    student_id TEXT NOT NULL REFERENCES students(student_id),
    verified_units INTEGER NOT NULL CHECK (verified_units >= 0),
    policy_version TEXT NOT NULL,
    verification_method TEXT NOT NULL,
    verified_by TEXT NOT NULL,
    verified_at TEXT NOT NULL,
    notes TEXT
);

CREATE INDEX IF NOT EXISTS idx_confirmed_charges_period_student
    ON confirmed_charges(period_id, student_id);

CREATE TABLE IF NOT EXISTS adjustments (
    adjustment_id INTEGER PRIMARY KEY AUTOINCREMENT,
    period_id TEXT NOT NULL REFERENCES periods(period_id),
    student_id TEXT NOT NULL REFERENCES students(student_id),
    units INTEGER NOT NULL,
    reason TEXT NOT NULL,
    approved_by TEXT NOT NULL,
    approved_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_adjustments_period_student
    ON adjustments(period_id, student_id);

CREATE TABLE IF NOT EXISTS exceptions (
    exception_id INTEGER PRIMARY KEY AUTOINCREMENT,
    event_uid TEXT,
    station_id TEXT,
    reason TEXT NOT NULL,
    details_json TEXT,
    status TEXT NOT NULL CHECK (status IN ('OPEN', 'RESOLVED')),
    created_at TEXT NOT NULL,
    resolution TEXT,
    reviewed_by TEXT,
    reviewed_at TEXT
);

CREATE VIEW IF NOT EXISTS balances AS
WITH period_students AS (
    SELECT period_id, student_id FROM allowances
    UNION
    SELECT period_id, student_id FROM confirmed_charges
    UNION
    SELECT period_id, student_id FROM adjustments
)
SELECT
    ps.period_id AS period_id,
    ps.student_id AS student_id,
    COALESCE(a.units, 0) AS allowance,
    COALESCE((
        SELECT SUM(c.verified_units)
        FROM confirmed_charges c
        WHERE c.period_id = ps.period_id AND c.student_id = ps.student_id
    ), 0) AS confirmed_used,
    COALESCE((
        SELECT SUM(j.units)
        FROM adjustments j
        WHERE j.period_id = ps.period_id AND j.student_id = ps.student_id
    ), 0) AS adjusted,
    (
        COALESCE(a.units, 0)
        + COALESCE((
            SELECT SUM(j.units)
            FROM adjustments j
            WHERE j.period_id = ps.period_id AND j.student_id = ps.student_id
        ), 0)
        - COALESCE((
            SELECT SUM(c.verified_units)
            FROM confirmed_charges c
            WHERE c.period_id = ps.period_id AND c.student_id = ps.student_id
        ), 0)
    ) AS confirmed_balance,
    CASE
        WHEN (
            COALESCE(a.units, 0)
            + COALESCE((
                SELECT SUM(j.units)
                FROM adjustments j
                WHERE j.period_id = ps.period_id AND j.student_id = ps.student_id
            ), 0)
            - COALESCE((
                SELECT SUM(c.verified_units)
                FROM confirmed_charges c
                WHERE c.period_id = ps.period_id AND c.student_id = ps.student_id
            ), 0)
        ) < 0
        THEN -(
            COALESCE(a.units, 0)
            + COALESCE((
                SELECT SUM(j.units)
                FROM adjustments j
                WHERE j.period_id = ps.period_id AND j.student_id = ps.student_id
            ), 0)
            - COALESCE((
                SELECT SUM(c.verified_units)
                FROM confirmed_charges c
                WHERE c.period_id = ps.period_id AND c.student_id = ps.student_id
            ), 0)
        )
        ELSE 0
    END AS overage_units
FROM period_students ps
LEFT JOIN allowances a
    ON a.period_id = ps.period_id AND a.student_id = ps.student_id;
