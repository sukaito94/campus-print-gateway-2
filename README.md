# Campus Print Accounting (HP M751)

**Architecture revision: 2026-12-06. Status: design / hardware validation pending.**

This repository's active scope is now **accounting only**, not a print gateway. The target device is HP Color LaserJet Enterprise M751 (previously observed device identifier 094957; verify on site).

```text
Student workstation -- native print / HP driver --> HP M751
                                                     |
                                           accounting metadata only
                                                     v
                                 Linux collector --> SQLite ledger
                                                     |
                                                     v
                                      School settlement / collection
```

Linux must never receive, proxy, spool, inspect, hash, or submit print documents. No Linux print server, CUPS, custom print protocol, Windows Helper, per-job Linux authorization, real-time quota check or overprint lock is required. Printing must not depend on accounting service availability. Normal device identity and security controls remain necessary.

Free allowance is an accounting value only. Remaining allowance may be negative; printing continues and the school reconciles and collects overage under an approved administrative policy.

## Design and implementation order

1. [Hardware and policy validation](docs/current_state_checklist.md): verify firmware, storage, HP user attribution, direct printing and no allowance-based blocking. This is the go/no-go gate.
2. [Architecture](docs/architecture.md) and [workflow](docs/workflow.md).
3. [Data contract](docs/message_schema.md), [database design](docs/database_schema.md), [SQLite draft](database/accounting_schema.sql).
4. [Security](docs/security_notes.md), [reconciliation states](docs/state_machine.md), [implementation and tests](docs/handoff_tasks.md).
5. Begin with manual EWS export; automate only once the actual export format and semantics are validated.

The preferred source is HP Serverless Job Accounting (SJA) / Device User Statistics Log. Scheduled email is conditional on FutureSmart version and supported storage. HP's documentation associates access-code enforcement with Local Quota; do not assume that disabling Local Quota preserves reliable attribution. Validate the supported configuration and all enabled print paths before charging students. No artificial high quota is an accepted substitute for genuinely unrestricted allowance-based printing.

Legacy gateway, helper, SQL and test scripts remain for historical reference, not deployment. See [legacy notes](legacy/README.md). No live device configuration has been changed. No implementation or hardware validation is claimed.

## Manufacturer documentation

- [HP SJA configuration](https://support.hp.com/gb-en/document/ish_7139281-5186749-16)
- [HP SJA usage](https://support.hp.com/au-en/document/ish_4629697-7491669-16)
- [HP FutureSmart scheduled user statistics email](https://support.hp.com/my-en/document/ish_6894626-6894815-16)

## Windows Gatekeeper + Linux Accounting Implementation (Working Branch)

Building on the accounting-only boundaries above (metadata-only Linux, negative balances allowed without print blocking, and raw-vs-confirmed separation), this branch implements:

- [Linux Accounting Core](linux-accounting/README.md): Python 3 + FastAPI + SQLite ledger (`roster CSV import/update`, `station auth`, `idempotent /usage-events`, `negative-balance authorize`, `explicit verify-event`, and `settlement CSV export`).
- [Windows Gatekeeper Core & Diagnostics](windows-gatekeeper/README.md): .NET 10 LTS `LOCKED`/`UNLOCKED`/`DRAINING` state machine, persistent SQLite Outbox (`event_uid` preserved across retries and restart recovery), offline roster cache unlock, and safe Windows Spooler / Event 307 / SDDL ACL field diagnostic CLI.
- [Architecture Decisions](docs/architecture_decisions.md): Design choices, invariants, and boundaries extending PR #12.
- [Field Validation Matrix & Commands](docs/field_validation_matrix.md): Exact Windows + HP M751 field test commands, Matrices A/B/C, and implemented vs. pending-hardware verification status.

