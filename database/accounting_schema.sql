-- Draft, fresh SQLite DB only. No production migration. Enable foreign_keys on every connection.
PRAGMA foreign_keys = ON;
CREATE TABLE students (
 student_id TEXT PRIMARY KEY
);
CREATE TABLE device_users (
 device_id TEXT NOT NULL, source_user_id TEXT NOT NULL, epoch TEXT NOT NULL,
 student_id TEXT REFERENCES students(student_id),
 PRIMARY KEY(device_id,source_user_id,epoch)
);
CREATE TABLE periods (
 period_id TEXT PRIMARY KEY, starts_at TEXT NOT NULL, ends_at TEXT NOT NULL,
 CHECK(starts_at < ends_at)
);
CREATE TABLE allowances (
 period_id TEXT REFERENCES periods(period_id) NOT NULL,
 student_id TEXT REFERENCES students(student_id) NOT NULL,
 units INTEGER NOT NULL CHECK(units >= 0),
 PRIMARY KEY(period_id,student_id)
);
CREATE TABLE batches (
 batch_id TEXT PRIMARY KEY, device_id TEXT NOT NULL, observed_at TEXT NOT NULL,
 sanitized_digest TEXT NOT NULL UNIQUE,
 status TEXT NOT NULL CHECK(status IN ('RECEIVED','VALIDATED','RECONCILED','POSTED','QUARANTINED','REVIEW_REQUIRED'))
);
CREATE TABLE observations (
 observation_id INTEGER PRIMARY KEY,
 batch_id TEXT NOT NULL REFERENCES batches(batch_id),
 device_id TEXT NOT NULL, source_user_id TEXT NOT NULL, epoch TEXT NOT NULL,
 metric TEXT NOT NULL, observed_at TEXT NOT NULL,
 counter_value INTEGER NOT NULL CHECK(counter_value >= 0),
 FOREIGN KEY(device_id,source_user_id,epoch) REFERENCES device_users(device_id,source_user_id,epoch),
 UNIQUE(device_id,source_user_id,epoch,metric,observed_at)
);
CREATE TABLE usage_entries (
 entry_id INTEGER PRIMARY KEY,
 period_id TEXT NOT NULL REFERENCES periods(period_id),
 student_id TEXT NOT NULL REFERENCES students(student_id),
 before_id INTEGER NOT NULL REFERENCES observations(observation_id),
 after_id INTEGER NOT NULL UNIQUE REFERENCES observations(observation_id),
 counter_delta INTEGER NOT NULL CHECK(counter_delta >= 0),
 billable_units INTEGER NOT NULL CHECK(billable_units >= 0),
 policy_version TEXT NOT NULL, approved_by TEXT NOT NULL, approved_at TEXT NOT NULL,
 CHECK(before_id <> after_id)
);
CREATE TABLE adjustments (
 adjustment_id INTEGER PRIMARY KEY,
 period_id TEXT NOT NULL REFERENCES periods(period_id),
 student_id TEXT NOT NULL REFERENCES students(student_id),
 units INTEGER NOT NULL, reason TEXT NOT NULL, approved_by TEXT NOT NULL, approved_at TEXT NOT NULL
);
CREATE TABLE exceptions (
 exception_id INTEGER PRIMARY KEY, batch_id TEXT REFERENCES batches(batch_id),
 reason TEXT NOT NULL, status TEXT NOT NULL CHECK(status IN ('OPEN','RESOLVED')),
 resolution TEXT, reviewed_by TEXT, reviewed_at TEXT
);
-- Application must validate matching identities/epochs/metrics, ordering, term allocation,
-- source authenticity, nonoverlapping periods and approved unit conversion in a transaction.
-- Keep timestamps normalized UTC. Do not infer missing values or bill a baseline.
CREATE VIEW balances AS
 SELECT a.period_id,a.student_id,a.units AS allowance,
 COALESCE((SELECT SUM(u.billable_units) FROM usage_entries u WHERE u.period_id=a.period_id AND u.student_id=a.student_id),0) AS used,
 COALESCE((SELECT SUM(j.units) FROM adjustments j WHERE j.period_id=a.period_id AND j.student_id=a.student_id),0) AS adjusted,
 a.units + COALESCE((SELECT SUM(j.units) FROM adjustments j WHERE j.period_id=a.period_id AND j.student_id=a.student_id),0)
 - COALESCE((SELECT SUM(u.billable_units) FROM usage_entries u WHERE u.period_id=a.period_id AND u.student_id=a.student_id),0) AS balance
 FROM allowances a;
-- Negative balance is intentional. This database never controls printing.
