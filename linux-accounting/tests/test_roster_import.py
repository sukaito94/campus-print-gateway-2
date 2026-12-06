from __future__ import annotations

from pathlib import Path

import pytest

from campus_print_accounting.services import (
    RosterConflictError,
    RosterValidationError,
    authorize_card,
    get_roster_snapshot,
    import_roster_csv,
    ingest_usage_event,
    verify_and_post_event,
)
from campus_print_accounting.models import UsageEventIn


def _write_csv(path: Path, content: str) -> Path:
    path.write_text(content, encoding="utf-8")
    return path


def test_roster_import_card_replacement_preserves_student_ledger(conn, tmp_path: Path, period_id: str, station_creds):
    station_id, _ = station_creds
    csv1 = _write_csv(
        tmp_path / "roster1.csv",
        "student_id,card_uid,status,allowance_units\n"
        "S1001,aa:bb:cc:01,ACTIVE,10\n"
        "S1002,aa:bb:cc:02,ACTIVE,15\n",
    )
    res1 = import_roster_csv(conn, csv1, period_id=period_id)
    assert res1.students_created == 2
    assert res1.cards_assigned == 2
    assert res1.roster_version == 1

    # Post confirmed usage under old card
    evt = UsageEventIn(
        event_uid="evt-card-replace-001",
        station_id=station_id,
        session_id="sess-001",
        student_id="S1001",
        card_uid="AA:BB:CC:01",
        auth_mode="ONLINE",
        printer_queue="M751-BW",
        windows_job_id=10,
        count_source="SPOOLER_API",
        raw_total_pages=4,
        raw_pages_printed=4,
        raw_dm_copies=1,
        raw_event307_pages=4,
        raw_duplex="SIMPLEX",
        raw_color_mode="MONOCHROME",
        raw_job_status="COMPLETED",
        job_accepted_at="2026-10-01T10:00:00Z",
        job_observed_at="2026-10-01T10:00:05Z",
    )
    code, _ = ingest_usage_event(conn, station_id, evt)
    assert code == 201
    verify_and_post_event(conn, "evt-card-replace-001", period_id, 4, "v1", "admin")

    # Student S1001 loses card and gets a new NFC card UID
    csv2 = _write_csv(
        tmp_path / "roster2.csv",
        "student_id,card_uid,status,allowance_units\n"
        "S1001,dd:ee:ff:99,ACTIVE,10\n"
        "S1002,aa:bb:cc:02,ACTIVE,15\n",
    )
    res2 = import_roster_csv(conn, csv2, period_id=period_id)
    assert res2.cards_replaced == 1
    assert res2.roster_version == 2

    # Old card must no longer authorize
    old_auth = authorize_card(conn, "AA:BB:CC:01", period_id=period_id)
    assert old_auth.allowed is False
    assert old_auth.reason == "UNKNOWN_CARD"

    # New card authorizes and keeps S1001's balance (10 - 4 = 6)
    new_auth = authorize_card(conn, "dd:ee:ff:99", period_id=period_id)
    assert new_auth.allowed is True
    assert new_auth.student_id == "S1001"
    assert new_auth.confirmed_balance == 6


def test_roster_import_card_swap_and_inactive_revocation(conn, tmp_path: Path):
    csv1 = _write_csv(
        tmp_path / "r1.csv",
        "student_id,card_uid,status\nS1,CARD-A,ACTIVE\nS2,CARD-B,ACTIVE\n",
    )
    import_roster_csv(conn, csv1)

    # Swap cards between S1 and S2 in same CSV; Pass-1 revocations must run before Pass-2 inserts
    csv2 = _write_csv(
        tmp_path / "r2.csv",
        "student_id,card_uid,status\nS1,CARD-B,ACTIVE\nS2,CARD-A,ACTIVE\n",
    )
    res2 = import_roster_csv(conn, csv2)
    assert res2.cards_replaced == 2
    assert authorize_card(conn, "CARD-B").student_id == "S1"
    assert authorize_card(conn, "CARD-A").student_id == "S2"

    # Mark S2 inactive -> revokes card
    csv3 = _write_csv(
        tmp_path / "r3.csv",
        "student_id,card_uid,status\nS1,CARD-B,ACTIVE\nS2,,INACTIVE\n",
    )
    res3 = import_roster_csv(conn, csv3)
    assert res3.cards_revoked == 1
    assert authorize_card(conn, "CARD-A").allowed is False

    snap = get_roster_snapshot(conn)
    assert snap.unchanged is False
    assert snap.roster_version == res3.roster_version
    assert [e.student_id for e in snap.entries] == ["S1"]

    snap_same = get_roster_snapshot(conn, since_version=snap.roster_version)
    assert snap_same.unchanged is True
    assert snap_same.entries == []


def test_roster_import_conflict_rolls_back_atomically(conn, tmp_path: Path):
    csv1 = _write_csv(
        tmp_path / "base.csv",
        "student_id,card_uid\nS1,UID-1\nS2,UID-2\n",
    )
    import_roster_csv(conn, csv1)

    # Try assigning UID-2 (still active on S2) to S3 without revoking S2 -> must roll back S3 creation too!
    csv_bad = _write_csv(
        tmp_path / "bad.csv",
        "student_id,card_uid\nS3,UID-2\n",
    )
    with pytest.raises(RosterConflictError):
        import_roster_csv(conn, csv_bad)

    assert conn.execute("SELECT 1 FROM students WHERE student_id = 'S3';").fetchone() is None

    # Duplicate active card inside same CSV
    csv_dup = _write_csv(
        tmp_path / "dup.csv",
        "student_id,card_uid\nS4,UID-X\nS5,uid-x\n",
    )
    with pytest.raises(RosterValidationError):
        import_roster_csv(conn, csv_dup)
