# Implementation handoff

Status: design only. Hardware and policy validation precede implementation.

| Milestone | Deliverable | Acceptance |
|---|---|---|
| M0 | EWS/driver validation, sanitized export fixture, approved policy | Direct print independent of Linux, trustworthy individual attribution without allowance limit; no unresolved billing-critical gap |
| M1 | Python CLI import + SQLite | Manual import, validate actual export contract, reject malformed/unknown data, no print files; duplicate import no-op |
| M2 | Reconciliation + report | Baseline, deltas, resets/exceptions, term boundaries, approved unit mapping, signed balance, CSV export and audit adjustments |
| M3 | Optional scheduled collection | Verified HP email or approved supported metadata export, replay safe, monitoring, backup/restore |
| M4 | Handoff | Operator runbook, student mapping/provisioning, settlement review, retention and recovery instructions |

Tests: initial baseline not billed; repeated batch/overlapping snapshots not double-billed; malformed input and conflicting duplicates rejected; nonnegative deltas; reset/replacement and missing identity quarantined; mono/color and sheets/impressions not conflated; cross-period usage flagged; negative balance continues without any device-side action; adjustments auditable; rollback/restart idempotent; backup/restore; no print data received; accounting offline does not block print (site test).

Do not implement a custom Windows Helper, spool receiver, CUPS, quota enforcement, web dashboard, Docker or external DB in MVP. Optional read-only portal only after core validation. Keep legacy artifacts unexecuted; no destructive migration.
