from __future__ import annotations

import csv
from pathlib import Path

from fastapi.testclient import TestClient

from campus_print_accounting.models import UsageEventIn
from campus_print_accounting.services import (
    add_adjustment,
    export_settlement_csv,
    import_roster_csv,
    ingest_usage_event,
    verify_and_post_event,
)


def test_negative_balance_does_not_block_and_settlement_separates_unverified(
    conn, client: TestClient, station_creds, period_id: str, tmp_path: Path
):
    station_id, api_key = station_creds
    csv_file = tmp_path / "roster.csv"
    # S1001 has allowance 5; S1002 has NO allowance row yet!
    csv_file.write_text(
        "student_id,card_uid,status,allowance_units\n"
        "S1001,CARD01,ACTIVE,5\n"
        "S1002,CARD02,ACTIVE,\n",
        encoding="utf-8",
    )
    import_roster_csv(conn, csv_file, period_id=period_id)

    # S1001 verified usage of 12 units -> balance = 5 - 12 = -7, overage = 7
    e1 = UsageEventIn(
        event_uid="evt-neg-001",
        station_id=station_id,
        session_id="s-1",
        student_id="S1001",
        card_uid="CARD01",
        auth_mode="ONLINE",
        printer_queue="M751-BW",
        windows_job_id=1,
        count_source="SPOOLER_API",
        raw_total_pages=12,
        raw_pages_printed=12,
        raw_dm_copies=1,
        raw_event307_pages=12,
        raw_duplex="SIMPLEX",
        raw_color_mode="MONOCHROME",
        raw_job_status="COMPLETED",
        job_accepted_at="2026-10-10T12:00:00Z",
        job_observed_at="2026-10-10T12:00:05Z",
    )
    ingest_usage_event(conn, station_id, e1)
    verify_and_post_event(conn, "evt-neg-001", period_id, 12, "v1", "admin")

    # Also add an UNVERIFIED event for S1001 (must NOT be subtracted from balance)
    e2 = UsageEventIn(
        event_uid="evt-neg-002-unverified",
        station_id=station_id,
        session_id="s-2",
        student_id="S1001",
        card_uid="CARD01",
        auth_mode="ONLINE",
        printer_queue="M751-Color",
        windows_job_id=2,
        count_source="SPOOLER_API",
        raw_total_pages=50,
        raw_pages_printed=50,
        raw_dm_copies=1,
        raw_event307_pages=50,
        raw_duplex="SIMPLEX",
        raw_color_mode="COLOR",
        raw_job_status="COMPLETED",
        job_accepted_at="2026-10-11T12:00:00Z",
        job_observed_at="2026-10-11T12:00:05Z",
    )
    ingest_usage_event(conn, station_id, e2)

    # S1002 has NO allowance row, gets verified usage of 3 units and adjustment of +1 -> balance = -2
    e3 = UsageEventIn(
        event_uid="evt-no-allowance-003",
        station_id=station_id,
        session_id="s-3",
        student_id="S1002",
        card_uid="CARD02",
        auth_mode="OFFLINE_CACHE",
        printer_queue="M751-BW",
        windows_job_id=3,
        count_source="SPOOLER_API",
        raw_total_pages=3,
        raw_pages_printed=3,
        raw_dm_copies=1,
        raw_event307_pages=None,
        raw_duplex="SIMPLEX",
        raw_color_mode="MONOCHROME",
        raw_job_status="COMPLETED",
        job_accepted_at="2026-10-12T09:00:00Z",
        job_observed_at="2026-10-12T09:00:05Z",
    )
    ingest_usage_event(conn, station_id, e3)
    verify_and_post_event(conn, "evt-no-allowance-003", period_id, 3, "v1", "admin")
    add_adjustment(conn, period_id, "S1002", 1, "Compensation for jam", "admin")

    # Authorizing S1001 with balance -7 MUST STILL SUCCEED!
    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}
    auth = client.post(
        "/api/v1/sessions/authorize",
        headers=headers,
        json={"station_id": station_id, "card_uid": "CARD01", "period_id": period_id},
    )
    assert auth.status_code == 200
    body = auth.json()
    assert body["allowed"] is True
    assert body["confirmed_balance"] == -7
    assert body["overage_units"] == 7
    assert body["negative_balance_permitted"] is True

    # Export settlement CSV
    out_csv = tmp_path / "settlement.csv"
    export_settlement_csv(conn, period_id, out_csv)
    with out_csv.open("r", encoding="utf-8", newline="") as f:
        rows = {r["student_id"]: r for r in csv.DictReader(f)}

    assert rows["S1001"]["allowance_units"] == "5"
    assert rows["S1001"]["confirmed_used_units"] == "12"
    assert rows["S1001"]["confirmed_balance_units"] == "-7"
    assert rows["S1001"]["overage_units"] == "7"
    assert rows["S1001"]["unverified_event_count"] == "1"
    assert rows["S1001"]["has_pending_unverified"] == "true"

    # S1002 with no allowances row is STILL included via balances UNION
    assert rows["S1002"]["allowance_units"] == "0"
    assert rows["S1002"]["confirmed_used_units"] == "3"
    assert rows["S1002"]["adjustment_units"] == "1"
    assert rows["S1002"]["confirmed_balance_units"] == "-2"
    assert rows["S1002"]["overage_units"] == "2"
    assert rows["S1002"]["unverified_event_count"] == "0"
    assert rows["S1002"]["has_pending_unverified"] == "false"
