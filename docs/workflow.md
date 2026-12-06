# Operational workflow

1. School imports stable student identifiers, term boundaries and approved allowances; separately provision device accounts using approved credential handling.
2. Student prints directly to HP M751. Device performs any native identity checks and records usage. Linux is not consulted.
3. Operator exports Device User Statistics Log from EWS; later a validated scheduled email path may deliver the same metadata.
4. Importer checks source, schema, device identity, timestamp, duplicate file/snapshot identity, counter units and mapped user. Untrusted, unknown, out-of-order or ambiguous data are quarantined.
5. For validated cumulative counters, establish an initial baseline; calculate only differences between successive snapshots for the same device/user/counter epoch. First snapshot is not assumed to be new usage. Negative deltas, reset, wrap, replacement, identity reuse, missing rows and gaps require review; never silently charge or infer zero.
6. Post approved deltas once in a transaction. Compare device aggregate counters when available; discrepancy becomes an exception, not a guessed allocation.
7. Compute balance = allowance + approved adjustments - approved usage. Negative balance is permitted with no print-side effect. Separate mono/color and media units until policy defines billable units.
8. Capture start/end-of-term snapshots and reconcile boundaries. A snapshot spanning terms cannot be automatically split; resolve before finalizing. If only cumulative reports exist, do not invent per-job timestamps.
9. Export dated, reproducible settlement report with period, student ID, allowance, usage, adjustments, remaining balance, overage and approved tariff reference. School reviews exceptions, disputes, corrections and collection. Store audit history.
10. On collector downtime, direct printing continues. Restore or backfill verified snapshots; flag unrecoverable gaps. Never guess individual charges.

No real-time authorize/confirm/cancel/lock/refund flow exists in this architecture.
