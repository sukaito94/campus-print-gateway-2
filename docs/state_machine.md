# Accounting reconciliation states

The old print-job state machine and account locking are retired.

Batch: RECEIVED -> VALIDATED -> RECONCILED -> POSTED, or QUARANTINED / REVIEW_REQUIRED. A duplicate import is a no-op; conflicting values require review. Initial counter is BASELINE, subsequent valid difference is a candidate usage entry. A reset, wrap, gap, mapping change or cross-term observation is REVIEW_REQUIRED until resolved. Never silently turn a negative counter delta into a charge.

Settlement: DRAFT -> REVIEWED -> EXPORTED; corrections are auditable subsequent adjustments under school policy. Negative balances are ordinary ledger values, never a state transition that blocks printing. Accounting processing failure does not alter the device print workflow.
