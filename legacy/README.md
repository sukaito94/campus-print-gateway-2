# Legacy designs (not active)

Previous designs: custom web PDF upload and Job Ticket UI; then Windows-native printing through Linux Print Receiver, spool/analyzer, Windows Helper, database authorization, CUPS, and overprint lock.

Both are superseded by the 2026-12-06 HP M751 accounting-only design. Git history preserves original specifications. Existing linux-gateway and windows-helper directories, database/schema.sql, database/seed_users.sql and scripts/test_cups_print.sh, inspect_received_file.sh, fake_pending_job.py remain historical artifacts only. Do not execute or deploy them under the current design. No production data migration or service removal is authorized by this documentation change.

Active entry point: [README](../README.md). Active schema draft: [accounting_schema.sql](../database/accounting_schema.sql).
