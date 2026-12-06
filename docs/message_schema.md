# Accounting data contract (replaces Control Channel)

No client-control channel or per-document authorization messages exist.

The actual HP export columns, delimiters, timestamps and counter semantics must be confirmed using a sanitized real sample. The following is an internal normalized record, not a claim about HP CSV format:

```json
{"device_id":"m751-test","source_user_id":"synthetic-001","observed_at":"2026-12-06T10:00:00Z","epoch":"initial","metric":"mono_impressions","counter_value":120,"source_batch_id":"synthetic-batch-001"}
```

Required: stable device identity, stable source user mapping, observed time with timezone, counter epoch, metric/unit, nonnegative integer counter value and source batch identity. Keep mono/color, sheets/impressions and media categories distinct; map to billable units only by approved policy. Record missing fields as missing, not zero. A cumulative observation is not a job. Do not ingest document titles, print files, spool hashes, passwords or access codes. Source digest covers sanitized accounting payload only. Retain unknown/guest rows for aggregate reconciliation without attributing them to students. Validate sender/transport separately from file format; email From alone is not authentication.
