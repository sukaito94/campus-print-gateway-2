from __future__ import annotations

import sqlite3
from pathlib import Path

import pytest

from campus_print_accounting.models import UsageEventIn
from campus_print_accounting.services import (
    AccountingError,
    VerificationError,
    backup_sqlite_db,
    create_period,
    get_roster_snapshot,
    import_roster_csv,
    ingest_usage_event,
    verify_and_post_event,
    verify_batch_csv,
)


def _event(station_id: str, uid: str, accepted_at: str, status: str = "COMPLETED") -> UsageEventIn:
    return UsageEventIn(
        event_uid=uid,
        station_id=station_id,
        session_id="sess-01",
        student_id="SYNTH-S001",
        card_uid="CARD01",
        auth_mode="ONLINE",
        printer_queue="M751-BW",
        windows_job_id=7,
        count_source="SPOOLER_API",
        raw_total_pages=2,
        raw_job_status=status,
        job_accepted_at=accepted_at,
        job_observed_at=accepted_at,
    )


@pytest.fixture()
def roster(conn, period_id: str, tmp_path: Path) -> None:
    csv_file = tmp_path / "roster.csv"
    csv_file.write_text("student_id,card_uid,status\nSYNTH-S001,CARD01,ACTIVE\n", encoding="utf-8")
    import_roster_csv(conn, csv_file)


def test_roster_snapshot_resent_when_station_is_ahead_after_restore(conn, roster) -> None:
    """A station that cached version N must get a full snapshot if the server was restored to < N."""
    current = get_roster_snapshot(conn).roster_version
    assert get_roster_snapshot(conn, since_version=current).unchanged is True

    ahead = get_roster_snapshot(conn, since_version=current + 5)
    assert ahead.unchanged is False
    assert [e.student_id for e in ahead.entries] == ["SYNTH-S001"]


def test_verify_rejects_period_that_does_not_contain_job(conn, roster, station_creds, period_id: str, tmp_path: Path) -> None:
    station_id, _ = station_creds
    create_period(conn, "2027-spring", "2027-02-01T00:00:00Z", "2027-07-01T00:00:00Z")
    ingest_usage_event(conn, station_id, _event(station_id, "evt-fall", "2026-10-05T08:30:00Z"))

    with pytest.raises(VerificationError, match="outside period"):
        verify_and_post_event(conn, "evt-fall", "2027-spring", 2, "v1", "op")

    batch = tmp_path / "batch.csv"
    batch.write_text(
        "event_uid,action,period_id,verified_units,policy_version,verified_by\n"
        "evt-fall,VERIFY,2027-spring,2,v1,op\n",
        encoding="utf-8",
    )
    with pytest.raises(VerificationError, match="outside period"):
        verify_batch_csv(conn, batch)
    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 0

    # The matching period still works.
    verify_and_post_event(conn, "evt-fall", period_id, 2, "v1", "op")
    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 1


def test_drain_timeout_events_go_to_exception_review(conn, roster, station_creds) -> None:
    station_id, _ = station_creds
    status, ack = ingest_usage_event(
        conn, station_id, _event(station_id, "evt-drain", "2026-10-05T08:30:00Z", "INTERRUPTED_BY_DRAIN_TIMEOUT")
    )
    assert status == 201
    assert ack.verification_status == "EXCEPTION_REVIEW"


def test_failed_backup_leaves_no_temp_file(db_path: Path, tmp_path: Path, monkeypatch) -> None:
    out_dir = tmp_path / "backups"

    class FailingSource:
        def backup(self, target) -> None:  # noqa: ANN001
            target.execute("CREATE TABLE partial(x);")  # temp file now exists on disk
            raise sqlite3.OperationalError("disk full")

        def close(self) -> None:
            pass

    monkeypatch.setattr("campus_print_accounting.services.connect_db", lambda _path: FailingSource())
    with pytest.raises(sqlite3.OperationalError):
        backup_sqlite_db(db_path, out_dir / "accounting.db")
    assert list(out_dir.iterdir()) == []


def test_backup_missing_source_raises(tmp_path: Path) -> None:
    with pytest.raises(AccountingError):
        backup_sqlite_db(tmp_path / "nope.db", tmp_path / "out.db")
