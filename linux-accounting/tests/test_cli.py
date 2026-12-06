from __future__ import annotations

import csv
import json
from pathlib import Path

from campus_print_accounting.cli import main
from campus_print_accounting.db import connect_db
from campus_print_accounting.models import UsageEventIn
from campus_print_accounting.services import ingest_usage_event


def test_cli_end_to_end_commands(tmp_path: Path, capsys):
    db_file = tmp_path / "cli_test.db"
    roster_csv = tmp_path / "roster.csv"
    roster_csv.write_text("student_id,card_uid,status\nS1001,CARD01,ACTIVE\n", encoding="utf-8")
    allow_csv = tmp_path / "allowances.csv"
    allow_csv.write_text("student_id,allowance_units\nS1001,10\n", encoding="utf-8")
    out_csv = tmp_path / "settlement.csv"

    assert main(["init-db", "--db", str(db_file)]) == 0
    assert main(["register-station", "--db", str(db_file), "--station-id", "st-1", "--name", "Station 1", "--api-key", "secret123"]) == 0
    assert main(["create-period", "--db", str(db_file), "--period-id", "2026-fall", "--starts-at", "2026-09-01T00:00:00Z", "--ends-at", "2027-02-01T00:00:00Z"]) == 0
    assert main(["import-roster", "--db", str(db_file), "--csv", str(roster_csv)]) == 0
    assert main(["import-allowances", "--db", str(db_file), "--period-id", "2026-fall", "--csv", str(allow_csv)]) == 0
    capsys.readouterr()

    conn = connect_db(db_file)
    try:
        ingest_usage_event(
            conn,
            "st-1",
            UsageEventIn(
                event_uid="evt-cli-1",
                station_id="st-1",
                session_id="sess-cli",
                student_id="S1001",
                card_uid="CARD01",
                auth_mode="ONLINE",
                printer_queue="M751-BW",
                windows_job_id=9,
                count_source="SPOOLER_API",
                raw_total_pages=14,
                raw_pages_printed=14,
                raw_dm_copies=1,
                raw_event307_pages=14,
                raw_duplex="SIMPLEX",
                raw_color_mode="MONOCHROME",
                raw_job_status="COMPLETED",
                job_accepted_at="2026-10-15T10:00:00Z",
                job_observed_at="2026-10-15T10:00:05Z",
            ),
        )
    finally:
        conn.close()

    assert main(["list-unverified", "--db", str(db_file)]) == 0
    listed = json.loads(capsys.readouterr().out)
    assert len(listed) == 1
    assert listed[0]["event_uid"] == "evt-cli-1"

    assert main([
        "verify-event",
        "--db", str(db_file),
        "--event-uid", "evt-cli-1",
        "--period-id", "2026-fall",
        "--verified-units", "14",
        "--policy-version", "v1",
        "--verified-by", "admin",
    ]) == 0
    assert main([
        "add-adjustment",
        "--db", str(db_file),
        "--period-id", "2026-fall",
        "--student-id", "S1001",
        "--units", "2",
        "--reason", "Test credit",
        "--approved-by", "admin",
    ]) == 0
    assert main(["export-settlement", "--db", str(db_file), "--period-id", "2026-fall", "--output", str(out_csv)]) == 0

    with out_csv.open("r", encoding="utf-8", newline="") as f:
        rows = list(csv.DictReader(f))
    assert len(rows) == 1
    assert rows[0]["confirmed_balance_units"] == "-2"
    assert rows[0]["overage_units"] == "2"
