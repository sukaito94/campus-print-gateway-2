# Accounting database

Use SQLite for MVP; see [accounting_schema.sql](../database/accounting_schema.sql), a fresh schema draft, not an in-place migration. The old PostgreSQL schema and seed script are legacy. No credentials or print documents are stored.

- students: stable school ID and status for mapping/reporting only (never print authorization).
- device_users: stable source identity mapped to a student, with explicit epoch for reuse.
- periods / allowances: approved term interval and allowance.
- batches / observations: sanitized source provenance and cumulative counters. Unique source digest plus unique device/user/epoch/metric/time prevents duplicate observations.
- usage_entries: approved nonnegative delta with before/after observation references; unique after-observation prevents duplicate posting. Baseline alone does not incur usage.
- adjustments: signed changes, reason and reviewer; append corrections rather than overwrite historical usage.
- exceptions: review queue for resets, missing mappings, discrepancy, term crossing, unsupported counter types or duplicate conflicts.

Balance in billable units = allowance + signed adjustments - approved billable usage. Only approved unit conversion and term allocation may be used. No nonnegative balance constraint or locking status. Overage = max(0, -balance); monetary charge is a separate school-approved tariff calculation. Preserve rate version and settlement export provenance outside the draft schema until the billing policy is specified. Import and post atomically; retries must be idempotent. Validate schema, backups and reconciliations before real billing.
