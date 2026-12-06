from __future__ import annotations

from pathlib import Path

from fastapi.testclient import TestClient

from campus_print_accounting.services import import_roster_csv


def test_station_auth_and_plaintext_not_stored(conn, client: TestClient, station_creds):
    station_id, api_key = station_creds

    # Plaintext key must never appear in stations table
    row = conn.execute(
        "SELECT api_key_salt, api_key_hash FROM stations WHERE station_id = ?;",
        (station_id,),
    ).fetchone()
    assert row is not None
    assert api_key not in row["api_key_hash"]
    assert api_key not in row["api_key_salt"]

    # Missing auth -> 401
    r1 = client.get("/api/v1/roster/snapshot")
    assert r1.status_code == 401

    # Wrong bearer -> 401
    r2 = client.get(
        "/api/v1/roster/snapshot",
        headers={"X-Station-Id": station_id, "Authorization": "Bearer wrong-token"},
    )
    assert r2.status_code == 401

    # Mismatched payload station_id -> 403
    r3 = client.post(
        "/api/v1/sessions/authorize",
        headers={"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"},
        json={"station_id": "other-station", "card_uid": "AA11"},
    )
    assert r3.status_code == 403


def test_privacy_rejects_document_title_filename_or_spool_hash(
    conn, client: TestClient, station_creds, tmp_path: Path
):
    station_id, api_key = station_creds
    csv_file = tmp_path / "roster.csv"
    csv_file.write_text("student_id,card_uid\nS1001,CARD01\n", encoding="utf-8")
    import_roster_csv(conn, csv_file)

    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}

    base_event = {
        "event_uid": "evt-privacy-001",
        "station_id": station_id,
        "session_id": "sess-001",
        "student_id": "S1001",
        "card_uid": "CARD01",
        "auth_mode": "ONLINE",
        "printer_queue": "M751-BW",
        "windows_job_id": 12,
        "count_source": "SPOOLER_API",
        "raw_total_pages": 2,
        "raw_pages_printed": 2,
        "raw_dm_copies": 1,
        "raw_event307_pages": 2,
        "raw_duplex": "SIMPLEX",
        "raw_color_mode": "MONOCHROME",
        "raw_job_status": "COMPLETED",
        "job_accepted_at": "2026-10-01T10:00:00Z",
        "job_observed_at": "2026-10-01T10:00:05Z",
    }

    for forbidden_key, forbidden_val in [
        ("document_name", "midterm_exam.pdf"),
        ("filename", "secret.docx"),
        ("spool_hash", "deadbeef"),
        ("content", "base64pdf"),
    ]:
        bad_payload = dict(base_event)
        bad_payload[forbidden_key] = forbidden_val
        resp = client.post("/api/v1/usage-events", headers=headers, json=bad_payload)
        assert resp.status_code == 422, f"Expected 422 for forbidden field {forbidden_key}"

    assert conn.execute("SELECT COUNT(*) FROM raw_print_events;").fetchone()[0] == 0


def test_health_heartbeat_and_roster_snapshot_endpoint(conn, client: TestClient, station_creds, tmp_path: Path):
    station_id, api_key = station_creds
    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}

    h = client.get("/health")
    assert h.status_code == 200
    assert h.json() == {"status": "ok"}

    csv_file = tmp_path / "roster.csv"
    csv_file.write_text("student_id,card_uid\nS1001,CARD01\n", encoding="utf-8")
    import_roster_csv(conn, csv_file)

    hb = client.post(
        "/api/v1/stations/heartbeat",
        headers=headers,
        json={
            "station_id": station_id,
            "gatekeeper_state": "LOCKED",
            "pending_outbox_count": 2,
            "observed_at": "2026-12-06T10:00:00Z",
        },
    )
    assert hb.status_code == 200
    assert hb.json()["roster_version"] == 1

    st_row = conn.execute(
        "SELECT last_state, pending_outbox_count FROM stations WHERE station_id = ?;",
        (station_id,),
    ).fetchone()
    assert st_row["last_state"] == "LOCKED"
    assert st_row["pending_outbox_count"] == 2

    snap1 = client.get("/api/v1/roster/snapshot", headers=headers)
    assert snap1.status_code == 200
    assert snap1.json()["unchanged"] is False
    assert len(snap1.json()["entries"]) == 1

    snap2 = client.get("/api/v1/roster/snapshot?since_version=1", headers=headers)
    assert snap2.status_code == 200
    assert snap2.json()["unchanged"] is True
    assert snap2.json()["entries"] == []

