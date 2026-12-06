# AGENTS.md — Campus Print Gatekeeper & Accounting Guidelines

Repository instructions for contributors and coding agents working on `feat/windows-gatekeeper-accounting` (based on PR #12 `refactor/hp-m751-accounting-only`).

## 1. Branch & Scope Policy

- **Preserve PR #12 & Legacy Artifacts**: Do not delete or rewrite `database/accounting_schema.sql`, `legacy/`, `linux-gateway/`, or `windows-helper/`. Those directories remain intact as historical/design references.
- **Never touch or merge `main`** unless the user explicitly instructs doing so.
- Keep `linux-accounting/` (Python 3.12 + FastAPI + SQLite) and `windows-gatekeeper/` (C# / .NET 10 LTS) cleanly decoupled.

## 2. Non-Negotiable Privacy & Security Boundaries

- **Linux is strictly metadata-only**: Linux must never receive, proxy, spool, store, or hash print documents, document titles/filenames (`pDocument` / Event ID 307 `<Param2>`), or spool contents.
- **Strict API schemas**: All incoming FastAPI request models in `linux-accounting/src/campus_print_accounting/models.py` MUST inherit `StrictModel(extra="forbid")` so unexpected document fields fail with HTTP `422`.
- **Windows Spooler & Event 307 privacy**: Never marshal `JOB_INFO_2W.pDocument` or extract Event 307 `<Param2>` (`DocumentName`).
- **No secrets or real student PII in Git**: Only commit synthetic fixtures (e.g., `SYNTH-S001`) and example configuration templates.

## 3. Accounting Invariants

- **`student_id` is the immutable accounting primary key**: NFC card UIDs live in `student_cards` with partial unique indexes so replacing a lost card preserves all historical `confirmed_charges`, `adjustments`, and balances under `student_id`.
- **Negative balances are allowed and NEVER block printing**: `authorize_card` and `GatekeeperEngine` must never reject an `ACTIVE` student due to zero or negative balance.
- **Raw telemetry vs. confirmed charges**: Incoming `/api/v1/usage-events` payloads are stored verbatim in `raw_print_events` (`PENDING_VERIFICATION` or `EXCEPTION_REVIEW`). Nothing enters `confirmed_charges` until an operator or approved policy runs `verify-event`.
- **Never assume `TotalPages * dmCopies` equals actual physical pages printed.** Both the Windows diagnostics correlator and Linux ingestion must preserve raw fields separately without inventing unverified multipliers.

## 4. Windows Gatekeeper & Field Validation Rules

- **State machine**: Maintain `LOCKED`, `UNLOCKED`, and `DRAINING`. Bind `(EventUid, SessionId, StudentId, CardUid, AuthMode)` immutably at job acceptance (`OnJobObservedAsync`).
- **Idempotency & crash safety**: Generate `EventUid` once at job acceptance, persist it to SQLite immediately, and reuse the exact same `EventUid` across outbox retries and `SERVICE_RESTART_RECOVERY` (`INTERRUPTED_BY_RESTART`).
- **Offline continuity**: When Linux is unreachable (`LinuxUnavailableException`), authorize against locally synced `cached_roster` (`AuthMode.OfflineCache`) and buffer events in SQLite Outbox for catch-up sync.
- **Field validation honesty**: **Do NOT treat printer ACL toggling, periodic ACL refresh, or post-hoc Spooler job deletion as proven reliable interception mechanisms** until real Windows + HP M751 field validation (`docs/field_validation_matrix.md` Matrices A/B/C) passes.
- **Diagnostic ACL safety**: `CampusPrint.Gatekeeper.Diagnostics` must default to read-only / `--dry-run`, require both `--apply` and a SHA-256 verified `--backup-file` for live mutations, and refuse locking/denying `SY` (`S-1-5-18`) or `BA` (`S-1-5-32-544`).

## 5. Verification Commands

Run before committing changes:

```bash
# Linux accounting unit, API & CLI tests
linux-accounting/.venv/bin/pytest -v linux-accounting/tests

# Windows Gatekeeper Core + Diagnostics build (including net10.0-windows target) & xUnit + live E2E tests
dotnet build windows-gatekeeper/CampusPrint.Gatekeeper.sln -c Release
dotnet test windows-gatekeeper/CampusPrint.Gatekeeper.sln -c Release --no-build --verbosity normal
```
