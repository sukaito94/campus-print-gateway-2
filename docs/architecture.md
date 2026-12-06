# Accounting-only architecture

## Mandatory boundaries

- Workstation sends document directly to HP M751 via a validated native driver/protocol. Linux is out of both document and authorization paths.
- Device provides attributable usage statistics. Linux accepts accounting metadata only: device ID, opaque user ID, capture time, counters and provenance. No document names, content, spool files, credentials or document hashes.
- Collector imports manual EWS CSV/TXT exports first. Preferred later automation: scheduled HP Device User Statistics Log email through school-approved SMTP/mailbox and a restricted attachment importer. No undocumented EWS API or scraping in MVP.
- SQLite on Linux stores raw sanitized observations, immutable approved usage deltas, student mapping, period allowances and adjustments. CLI exports administrative reports. systemd timer and web read-only portal are optional later.
- School owns allowance, tariff, settlement, notification, disputes and recovery. Linux has no authority to reject a print for negative balance.

## HP capability gates

HP Enterprise SJA documentation describes FutureSmart 4.6.1+ and UPD 6.6.5+ access-code prompts; scheduled email requires FutureSmart 5.5+ and mass storage. Exact M751 firmware, installed storage, user capacity and driver behavior are unknown. Access-code enforcement may depend on Local Quota. Verify that valid users can print without any allowance limit and that invalid/unattributed jobs are handled under school policy without enabling quota enforcement. If attribution cannot be trusted, stop automated individual billing and evaluate device-supported identity options; do not route documents through Linux as a workaround.

SNMP total counters may reconcile device-wide usage but cannot identify students. Validate units and coverage against device reports. Device reports may be cumulative snapshots, not job-level events. Preserve unmatched or guest usage as exceptions rather than assigning it to a student.

## Deployment

Linux: existing supported distribution, Python standard library, SQLite, restricted service account, local encrypted/protected storage, scheduled backup and restore test. No required Docker, PostgreSQL, MySQL, CUPS, document spool or custom Windows application. Printer and admin interfaces protected by ACL; allow only validated direct print paths. Accounting downtime must not interrupt printing.
