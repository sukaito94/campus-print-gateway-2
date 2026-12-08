# Architecture Decisions: Windows Gatekeeper + Linux Accounting Core

## Relationship to PR #12 (`refactor/hp-m751-accounting-only`)

PR #12 established the core non-negotiable boundaries for this repository:
1. **Linux is strictly metadata-only**: Linux never receives, proxies, spools, parses, hashes, or submits print files, and never runs CUPS.
2. **Negative balance never blocks printing**: Allowances are an accounting concept only; overage is reconciled and recovered administratively after printing.
3. **Raw device/client counters are never silently treated as settled charges** without validation.

This iteration builds directly on PR #12 rather than replacing its files. Because HP M751 FutureSmart firmware, Local Quota dependencies, and mass storage could not yet be validated on site—and workstations are shared Windows kiosks using NFC student cards—the entry-point control and job observation responsibilities live on Windows (`windows-gatekeeper/`), while Linux (`linux-accounting/`) acts purely as the authoritative metadata ledger, roster provider, and settlement exporter.

PR #12's [database/accounting_schema.sql](../database/accounting_schema.sql) and original design documents are preserved intact alongside this implementation.

## Key Implementation Decisions & Rationales

### 1. Stack Split: C# / .NET 10 LTS (Windows) + Python / FastAPI / SQLite (Linux)
- **Windows (`net10.0` Core + `net10.0-windows` Diagnostics)**: Win32 Spooler APIs (`winspool.drv`), `DEVMODEW` binary layout inspection, Windows Event Log (`System.Diagnostics.EventLog`), and SDDL security descriptor manipulation (`advapi32.dll`) map directly to .NET P/Invoke. Separating `CampusPrint.Gatekeeper.Core` (`net10.0`) from `CampusPrint.Gatekeeper.Diagnostics` (`net10.0-windows` with `EnableWindowsTargeting=true`) allows all state-machine, outbox, SQLite, XML-parsing, correlation, and SDDL unit tests to run automatically in Linux CI/dev environments while still compiling the Windows binary.
- **Linux (`Python 3.12` + `FastAPI` + `SQLite` WAL)**: Zero external DB server overhead, simple atomic transactions (`BEGIN IMMEDIATE`), strict Pydantic v2 boundary validation (`extra="forbid"`), and straightforward systemd/CLI administration.

### 2. Student Identity Primary Key (`student_id`) vs Mutable NFC Card (`card_uid`)
- **Decision**: `students.student_id` is the immutable accounting primary key. `student_cards` stores `(student_id, card_uid, is_active, assigned_at, revoked_at)` with SQLite partial unique indexes ensuring at most one active card per student and one active student per card UID.
- **Rationale**: When a student replaces a lost NFC card and the department imports an updated CSV, the previous card mapping is marked `is_active = 0` (`revoked_at` set) and the new card is linked to the same `student_id`. All historical `confirmed_charges`, `adjustments`, and balances remain unified under `student_id`.
- **Two-pass CSV import**: Revoking changed/inactive cards before inserting newly assigned active cards inside a single `BEGIN IMMEDIATE` transaction allows card swaps between two students in the same CSV without transient unique-index failures, while rolling back atomically on conflicts.

### 3. Raw Telemetry vs Confirmed Ledger Separation (Anti-Assumption Guard)
- **Decision**: Incoming `/api/v1/usage-events` payloads are stored verbatim in `raw_print_events` (`raw_total_pages`, `raw_pages_printed`, `raw_dm_copies`, `raw_event307_pages`, `count_source`, `raw_job_status`) with `verification_status = 'PENDING_VERIFICATION'` (or `'EXCEPTION_REVIEW'` for interrupted/unknown-student jobs). Nothing enters `confirmed_charges` until an operator or validated policy runs `verify-event`.
- **Rationale**: On Windows, `JOB_INFO_2W.TotalPages`, `PagesPrinted`, `DEVMODE.dmCopies`, and Event ID `307` (`Param8`) behave inconsistently across drivers (especially HP UPD, PDF viewers, and browsers). **Never assume `TotalPages * dmCopies` equals actual physical pages printed.** Both the Windows diagnostics correlator and Linux ingestion enforce this separation.

### 4. Privacy Boundary on Windows and Linux
- **Windows**: `WinSpoolNative.JOB_INFO_2W` keeps `pDocument` strictly for Win32 struct offset alignment and **never marshals or logs it**. `Event307XmlParser` explicitly ignores `<Param2>` (`DocumentName`).
- **Linux**: Pydantic models inherit `StrictModel(extra="forbid")`, rejecting requests containing `document_name`, `filename`, `spool_hash`, or `content` with HTTP `422`.

### 5. `LOCKED` / `UNLOCKED` / `DRAINING` State Machine & Immutable Binding
- **Decision**: `GatekeeperEngine` starts in `Locked`, opens a session on `UnlockAsync`, binds new jobs immutably (`EventUid`, `SessionId`, `StudentId`, `CardUid`, `AuthMode`) at first acceptance (`OnJobObservedAsync`), and transitions through `Draining` when a timeout, manual lock, or second user swipe occurs while an in-flight job is still active.
- **Rationale**:
  - Prevents mid-job cancellation or misattributing Student A's finishing job to Student B when Student A walks away.
  - Prevents unlocking over unowned leftover jobs (`HasPendingUnauthorizedJobsAsync` returns `BlockedQueueNotEmpty`).

### 6. Persisted `event_uid`, Offline Roster Cache, and Restart Recovery
- **Decision**: `EventUid` (`Guid`) is generated once when a job is first accepted and persisted immediately to SQLite `in_flight_jobs`. Upon completion it moves atomically into `outbox_events` with the same `EventUid`. Linux computes a canonical `payload_sha256` on ingestion:
  - Identical replay -> HTTP `200 duplicate_ignored` (no-op).
  - Conflicting payload for same `event_uid` -> HTTP `409` + `OPEN` row in `exceptions`; Windows outbox marks the row `CONFLICT` instead of dropping or spinning.
- **Offline continuity**: When Linux is unreachable (`LinuxUnavailableException`), `UnlockAsync` falls back to the locally synced `cached_roster` SQLite table (`AuthMode.OfflineCache`) and writes jobs to the outbox for later catch-up sync.
- **Crash/restart recovery**: `RecoverOnStartupAsync()` forces state to `Locked`, closes open local sessions (`SERVICE_RESTART_RECOVERY`), promotes orphaned `in_flight_jobs` into `outbox_events` preserving the exact `EventUid` (`INTERRUPTED_BY_RESTART`), and resets `SENDING` outbox rows to `PENDING`.
- **Drain stall recovery**: if `DRAINING` sees no telemetry progress for `DrainStallTimeout` (default 10 min; paused/jammed job or a missed completion event), the remaining in-flight jobs are moved to the outbox with their original `EventUid` as `INTERRUPTED_BY_DRAIN_TIMEOUT` (Linux routes them to `EXCEPTION_REVIEW`) and the station locks, so one stuck job cannot block every later student.
- **Outage vs. rejection**: only network errors, timeouts and HTTP 5xx/408/429 count as "Linux unavailable" and enable the offline `cached_roster`. Any other 4xx (e.g. `401` after `deactivate-station`) is a rejection: unlock is denied (`STATION_REJECTED_HTTP_<code>`), the cache is not consulted, and the outbox retries 401/403 but parks other rejections (e.g. `422`) as `CONFLICT`.
- **Unlock attempt throttling**: an unknown/inactive card is checked before the current session is touched (a stray swipe never ends or drains another student's session); `MaxFailedUnlockAttempts` denials within `FailedUnlockWindow` block unlocks for `FailedUnlockCooldown` to slow card-UID guessing through the kiosk IPC.
- **IPC robustness**: each pipe connection is served on its own task with a 5 s request-read timeout and an 8 KB line limit, so an idle or flooding local client cannot block the kiosk UI.

### 7. Explicit Limits & Unverified Field Hypotheses
- **Printer ACL toggling / periodic ACL refresh / post-hoc Spooler job deletion are NOT treated as proven reliable interception.** Depending on HP driver spooler behavior, standard-user group membership, or direct network access to M751 IP ports (9100/631/515), ACL or deletion timing gaps may allow unauthenticated printing.
- Therefore, `CampusPrint.Gatekeeper.Diagnostics` defaults to read-only `--dry-run`, enforces SHA-256 verified ACL backups, blocks locking out `SY`/`BA`, and provides explicit field-test matrices in [field_validation_matrix.md](field_validation_matrix.md) to verify real Windows + HP M751 behavior before building a Windows background service.
