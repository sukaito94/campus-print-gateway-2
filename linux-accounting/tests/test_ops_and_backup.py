from __future__ import annotations

import csv
import json
from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from campus_print_accounting.cli import main
from campus_print_accounting.db import connect_db
from campus_print_accounting.models import UsageEventIn
from campus_print_accounting.services import (
    VerificationError,
    import_roster_csv,
    ingest_usage_event,
    verify_and_post_event,
)


def test_station_activate_deactivate_and_list_stations(
    db_path: Path, conn, client: TestClient, station_creds, capsys
):
    station_id, api_key = station_creds
    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}

    # Initially active -> 200 and heartbeat recorded
    r_ok = client.post(
        "/api/v1/stations/heartbeat",
        headers=headers,
        json={
            "station_id": station_id,
            "gatekeeper_state": "LOCKED",
            "pending_outbox_count": 0,
            "observed_at": "2026-12-06T10:00:00Z",
        },
    )
    assert r_ok.status_code == 200

    assert main(["list-stations", "--db", str(db_path), "--stale-after-minutes", "10"]) == 0
    listed = json.loads(capsys.readouterr().out)
    assert len(listed) == 1
    assert listed[0]["is_active"] is True
    assert listed[0]["is_stale"] is False

    # Deactivate station -> immediate 401 on API
    assert main(["deactivate-station", "--db", str(db_path), "--station-id", station_id]) == 0
    capsys.readouterr()
    assert client.get("/api/v1/roster/snapshot", headers=headers).status_code == 401

    # Reactivate -> 200 restored
    assert main(["activate-station", "--db", str(db_path), "--station-id", station_id]) == 0
    capsys.readouterr()
    assert client.get("/api/v1/roster/snapshot", headers=headers).status_code == 200


def test_exceptions_reject_event_unverified_csv_and_online_backup(
    db_path: Path, conn, period_id: str, station_creds, tmp_path: Path, capsys
):
    station_id, _ = station_creds
    roster_csv = tmp_path / "roster.csv"
    roster_csv.write_text("student_id,card_uid,status,allowance_units\nSYNTH-01,NFC-01,ACTIVE,10\n", encoding="utf-8")
    import_roster_csv(conn, roster_csv, period_id=period_id)

    # Event 1: normal pending (5 pages, 3 copies -> 15 must NOT be inferred in CSV)
    ingest_usage_event(
        conn,
        station_id,
        UsageEventIn(
            event_uid="evt-ops-1",
            station_id=station_id,
            session_id="sess-1",
            student_id="SYNTH-01",
            card_uid="NFC-01",
            auth_mode="ONLINE",
            printer_queue="M751-BW",
            windows_job_id=101,
            count_source="SPOOLER_AND_EVENT_307",
            raw_total_pages=5,
            raw_pages_printed=5,
            raw_dm_copies=3,
            raw_event307_pages=5,
            raw_duplex="DUPLEX",
            raw_color_mode="MONOCHROME",
            raw_job_status="COMPLETED",
            job_accepted_at="2026-10-20T09:00:00Z",
            job_observed_at="2026-10-20T09:00:10Z",
        ),
    )

    # Event 2: restart interrupted -> creates OPEN exception
    ingest_usage_event(
        conn,
        station_id,
        UsageEventIn(
            event_uid="evt-ops-2",
            station_id=station_id,
            session_id="sess-2",
            student_id="SYNTH-01",
            card_uid="NFC-01",
            auth_mode="OFFLINE_CACHE",
            printer_queue="M751-Color",
            windows_job_id=102,
            count_source="SPOOLER_API+RESTART_RECOVERY",
            raw_total_pages=4,
            raw_pages_printed=0,
            raw_dm_copies=1,
            raw_event307_pages=None,
            raw_duplex="SIMPLEX",
            raw_color_mode="COLOR",
            raw_job_status="INTERRUPTED_BY_RESTART",
            job_accepted_at="2026-10-20T10:00:00Z",
            job_observed_at="2026-10-20T10:01:00Z",
        ),
    )

    # Export unverified CSV: raw columns preserved verbatim, no computed multiplication column
    unv_csv = tmp_path / "unverified.csv"
    assert main(["export-unverified-csv", "--db", str(db_path), "--output", str(unv_csv)]) == 0
    capsys.readouterr()
    with unv_csv.open("r", encoding="utf-8", newline="") as f:
        rows = list(csv.DictReader(f))
    assert len(rows) == 2
    assert rows[0]["raw_total_pages"] == "5"
    assert rows[0]["raw_dm_copies"] == "3"
    assert "15" not in rows[0].values()

    # List exceptions (should have 1 OPEN)
    assert main(["list-exceptions", "--db", str(db_path), "--status", "OPEN"]) == 0
    excs = json.loads(capsys.readouterr().out)
    assert len(excs) == 1
    assert excs[0]["reason"] == "NON_NORMAL_JOB_STATUS"
    exc_id = excs[0]["exception_id"]

    # Reject evt-ops-2 -> sets REJECTED and resolves linked OPEN exception, zero charges created
    assert main([
        "reject-event",
        "--db", str(db_path),
        "--event-uid", "evt-ops-2",
        "--reason", "Cancelled before paper output",
        "--reviewed-by", "op-1",
    ]) == 0
    capsys.readouterr()

    with pytest.raises(VerificationError):
        verify_and_post_event(conn, "evt-ops-2", period_id, 4, "v1", "op-1")

    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 0
    assert conn.execute("SELECT status FROM exceptions WHERE exception_id = ?;", (exc_id,)).fetchone()[0] == "RESOLVED"

    # Also test resolve-exception directly on an injected OPEN exception
    conn.execute(
        "INSERT INTO exceptions(event_uid, station_id, reason, status, created_at) VALUES (?, ?, ?, 'OPEN', ?);",
        ("evt-ops-1", station_id, "MANUAL_CHECK", "2026-10-20T11:00:00Z"),
    )
    exc2_id = conn.execute("SELECT MAX(exception_id) FROM exceptions;").fetchone()[0]
    assert main([
        "resolve-exception",
        "--db", str(db_path),
        "--exception-id", str(exc2_id),
        "--resolution", "Confirmed OK",
        "--reviewed-by", "op-1",
    ]) == 0
    capsys.readouterr()

    # Online WAL-safe backup + PRAGMA integrity_check
    bak_db = tmp_path / "backups" / "accounting_bak.db"
    assert main(["backup-db", "--db", str(db_path), "--output", str(bak_db)]) == 0
    bak_out = json.loads(capsys.readouterr().out)
    assert bak_out["integrity_check"] == "ok"
    assert bak_db.is_file()

    bak_conn = connect_db(bak_db)
    try:
        cnt = bak_conn.execute("SELECT COUNT(*) FROM raw_print_events;").fetchone()[0]
        assert cnt == 2
    finally:
        bak_conn.close()


def test_verify_batch_csv_dry_run_execute_and_atomic_rollback(
    db_path: Path, conn, period_id: str, station_creds, tmp_path: Path, capsys
):
    station_id, _ = station_creds
    roster_csv = tmp_path / "roster.csv"
    roster_csv.write_text("student_id,card_uid,status,allowance_units\nSYNTH-B1,NFC-B1,ACTIVE,20\n", encoding="utf-8")
    import_roster_csv(conn, roster_csv, period_id=period_id)

    for idx, job_status in [(1, "COMPLETED"), (2, "INTERRUPTED_BY_RESTART"), (3, "COMPLETED")]:
        ingest_usage_event(
            conn,
            station_id,
            UsageEventIn(
                event_uid=f"evt-batch-{idx}",
                station_id=station_id,
                session_id=f"sess-b-{idx}",
                student_id="SYNTH-B1",
                card_uid="NFC-B1",
                auth_mode="ONLINE",
                printer_queue="M751-BW",
                windows_job_id=200 + idx,
                count_source="SPOOLER_API",
                raw_total_pages=4,
                raw_pages_printed=4,
                raw_dm_copies=1,
                raw_event307_pages=4,
                raw_duplex="SIMPLEX",
                raw_color_mode="MONOCHROME",
                raw_job_status=job_status,
                job_accepted_at="2026-10-25T10:00:00Z",
                job_observed_at="2026-10-25T10:00:05Z",
            ),
        )

    # First test atomic rollback: one valid VERIFY row + one bad period row -> ZERO charges posted
    bad_batch = tmp_path / "bad_batch.csv"
    bad_batch.write_text(
        "event_uid,period_id,verified_units,policy_version,verified_by,action,notes\n"
        f"evt-batch-1,{period_id},6,v1,op-batch,VERIFY,checked physical\n"
        "evt-batch-3,nonexistent-period,4,v1,op-batch,VERIFY,\n",
        encoding="utf-8",
    )
    capsys.readouterr()
    assert main(["verify-batch", "--db", str(db_path), "--csv", str(bad_batch)]) == 2
    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 0

    # Export template CSV and fill VERIFY, REJECT, SKIP
    exported = tmp_path / "exported_unverified.csv"
    assert main(["export-unverified-csv", "--db", str(db_path), "--output", str(exported)]) == 0
    capsys.readouterr()

    with exported.open("r", encoding="utf-8", newline="") as f:
        rows = list(csv.DictReader(f))
    assert len(rows) == 3

    for r in rows:
        if r["event_uid"] == "evt-batch-1":
            r["period_id"] = period_id
            r["verified_units"] = "6"
            r["action"] = "VERIFY"
            r["notes"] = "Verified physical pages"
        elif r["event_uid"] == "evt-batch-2":
            r["action"] = "REJECT"
            r["notes"] = "No paper ejected after restart"
        elif r["event_uid"] == "evt-batch-3":
            r["action"] = "SKIP"

    reviewed = tmp_path / "reviewed_batch.csv"
    with reviewed.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        writer.writeheader()
        writer.writerows(rows)

    # Dry-run validates without mutating DB
    assert main([
        "verify-batch",
        "--db", str(db_path),
        "--csv", str(reviewed),
        "--verified-by", "op-batch",
        "--policy-version", "v1",
        "--dry-run",
    ]) == 0
    dry_res = json.loads(capsys.readouterr().out)
    assert dry_res == {"dry_run": True, "verified": 1, "rejected": 1, "skipped": 1, "total_verified_units": 6}
    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 0

    # Live batch execution posts atomically
    assert main([
        "verify-batch",
        "--db", str(db_path),
        "--csv", str(reviewed),
        "--verified-by", "op-batch",
        "--policy-version", "v1",
    ]) == 0
    live_res = json.loads(capsys.readouterr().out)
    assert live_res == {"dry_run": False, "verified": 1, "rejected": 1, "skipped": 1, "total_verified_units": 6}

    statuses = {
        r["event_uid"]: r["verification_status"]
        for r in conn.execute("SELECT event_uid, verification_status FROM raw_print_events;").fetchall()
    }
    assert statuses["evt-batch-1"] == "VERIFIED_POSTED"
    assert statuses["evt-batch-2"] == "REJECTED"
    assert statuses["evt-batch-3"] == "PENDING_VERIFICATION"

    bal = conn.execute(
        "SELECT confirmed_used, confirmed_balance FROM balances WHERE period_id = ? AND student_id = 'SYNTH-B1';",
        (period_id,),
    ).fetchone()
    assert bal["confirmed_used"] == 6
    assert bal["confirmed_balance"] == 14

