# Retired Linux Print Gateway

This module is historical and must not be deployed for the 2026-12-06 accounting-only design. Linux does not receive or process print documents, run CUPS, authorize jobs or lock overprint accounts.

New scope: Python metadata collector, SQLite accounting ledger, CLI report export, optional scheduled ingestion. See [active architecture](../docs/architecture.md) and [handoff](../docs/handoff_tasks.md). Old environment templates are historical; do not populate or use them for the new service.
