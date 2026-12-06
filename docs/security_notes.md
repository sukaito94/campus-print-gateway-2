# Security and privacy

Linux is not a print server: do not expose a print receiver, accept documents, spool, parse document contents, or store filenames or document hashes. Accept accounting metadata only. Disable obsolete gateway services after dependency review and authorized migration; do not modify live infrastructure as part of this repository revision.

Use validated HP native identity; an arbitrary workstation username is not sufficient for individual billing. Test missing/incorrect/shared access codes and alternate paths (IPP, RAW, LPR, AirPrint if enabled). Allow only approved paths with reliable attribution or record unattributed usage for review. No allowance-based blocking. Network and abuse controls remain separate from accounting.

Protect printer EWS, use HTTPS/IPPS where supported, restrict admin access, protect account provisioning and avoid storing access codes on Linux or Git. For scheduled reports, use approved TLS mail transport, authenticated source or trusted relay, restricted mailbox and strict attachment parsing/size limits; reject unexpected content. Never execute attachments. Store only sanitized fields with retention and deletion policy approved by the school.

Use least-privilege service account, restrictive permissions, audit access and correction history, encrypted/protected backups and recovery tests. No real student data, access codes, secrets, raw logs, production database dumps or print files in Git. Define settlement approval and dispute procedure before individual recovery.
