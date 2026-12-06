from __future__ import annotations

from pathlib import Path

from fastapi.testclient import TestClient

from campus_print_accounting.services import import_roster_csv, verify_and_post_event


def test_idempotent_duplicate_and_conflicting_duplicate_and_unverified_isolation(
    conn, client: TestClient, station_creds, period_id: str, tmp_path: Path
):
    station_id, api_key = station_creds
    csv_file = tmp_path / "roster.csv"
    csv_file.write_text("student_id,card_uid,status,allowance_units\nS1001,CARD01,ACTIVE,20\n", encoding="utf-8")
    import_roster_csv(conn, csv_file, period_id=period_id)

    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}
    payload = {
        "event_uid": "11111111-1111-4111-8111-111111111111",
        "station_id": station_id,
        "session_id": "sess-01",
        "student_id": "S1001",
        "card_uid": "card01",
        "auth_mode": "ONLINE",
        "printer_queue": "M751-BW",
        "windows_job_id": 42,
        "count_source": "SPOOLER_AND_EVENT_307",
        "raw_total_pages": 5,
        "raw_pages_printed": 5,
        "raw_dm_copies": 3,
        "raw_event307_pages": 5,
        "raw_duplex": "DUPLEX",
        "raw_color_mode": "MONOCHROME",
        "raw_job_status": "COMPLETED",
        "job_accepted_at": "2026-10-05T08:30:00Z",
        "job_observed_at": "2026-10-05T08:30:10Z",
    }

    # First submission -> 201 PENDING_VERIFICATION, NOT posted to confirmed_charges!
    r1 = client.post("/api/v1/usage-events", headers=headers, json=payload)
    assert r1.status_code == 201
    b1 = r1.json()
    assert b1["outcome"] == "accepted_unverified"
    assert b1["verification_status"] == "PENDING_VERIFICATION"
    assert b1["confirmed_charge_created"] is False
    assert conn.execute("SELECT COUNT(*) FROM confirmed_charges;").fetchone()[0] == 0

    # Unverified count must NOT affect confirmed_balance yet (still 20)
    auth_before_verify = client.post(
        "/api/v1/sessions/authorize",
        headers=headers,
        json={"station_id": station_id, "card_uid": "CARD01", "period_id": period_id},
    )
    assert auth_before_verify.status_code == 200
    assert auth_before_verify.json()["confirmed_balance"] == 20

    # Identical retry -> 200 duplicate_ignored
    r2 = client.post("/api/v1/usage-events", headers=headers, json=payload)
    assert r2.status_code == 200
    assert r2.json()["outcome"] == "duplicate_ignored"
    assert conn.execute("SELECT COUNT(*) FROM raw_print_events;").fetchone()[0] == 1

    # Conflicting duplicate (same event_uid, mutated page count) -> 409 + OPEN exception
    conflicting = dict(payload)
    conflicting["raw_total_pages"] = 99
    r3 = client.post("/api/v1/usage-events", headers=headers, json=conflicting)
    assert r3.status_code == 409
    assert r3.json()["outcome"] == "conflicting_duplicate"
    exc_row = conn.execute(
        "SELECT reason, status FROM exceptions WHERE event_uid = ?;",
        (payload["event_uid"],),
    ).fetchone()
    assert exc_row is not None
    assert exc_row["reason"] == "CONFLICTING_DUPLICATE_EVENT"
    assert exc_row["status"] == "OPEN"

    # Explicit verification posts verified_units (e.g. operator verified 15 physical pages != naive assumption)
    charge_id = verify_and_post_event(
        conn,
        event_uid=payload["event_uid"],
        period_id=period_id,
        verified_units=15,
        policy_version="m751-test-v1",
        verified_by="operator-1",
    )
    assert charge_id > 0

    auth_after_verify = client.post(
        "/api/v1/sessions/authorize",
        headers=headers,
        json={"station_id": station_id, "card_uid": "CARD01", "period_id": period_id},
    )
    assert auth_after_verify.json()["confirmed_balance"] == 5


def test_interrupted_and_unknown_student_events_route_to_exception_review(
    conn, client: TestClient, station_creds, tmp_path: Path
):
    station_id, api_key = station_creds
    csv_file = tmp_path / "roster.csv"
    csv_file.write_text("student_id,card_uid\nS1001,CARD01\n", encoding="utf-8")
    import_roster_csv(conn, csv_file)

    headers = {"X-Station-Id": station_id, "Authorization": f"Bearer {api_key}"}

    # Restart recovery interrupted job
    r1 = client.post(
        "/api/v1/usage-events",
        headers=headers,
        json={
            "event_uid": "22222222-2222-4222-8222-222222222222",
            "station_id": station_id,
            "session_id": "sess-02",
            "student_id": "S1001",
            "card_uid": "CARD01",
            "auth_mode": "OFFLINE_CACHE",
            "printer_queue": "M751-Color",
            "windows_job_id": 7,
            "count_source": "SPOOLER_API+RESTART_RECOVERY",
            "raw_total_pages": 3,
            "raw_pages_printed": 1,
            "raw_dm_copies": 1,
            "raw_event307_pages": None,
            "raw_duplex": "SIMPLEX",
            "raw_color_mode": "COLOR",
            "raw_job_status": "INTERRUPTED_BY_RESTART",
            "job_accepted_at": "2026-10-06T09:00:00Z",
            "job_observed_at": "2026-10-06T09:01:00Z",
        },
    )
    assert r1.status_code == 201
    assert r1.json()["verification_status"] == "EXCEPTION_REVIEW"

    # Unknown student_id from offline stale cache must NOT fail with FK error; routes to EXCEPTION_REVIEW
    r2 = client.post(
        "/api/v1/usage-events",
        headers=headers,
        json={
            "event_uid": "33333333-3333-4333-8333-333333333333",
            "station_id": station_id,
            "session_id": "sess-03",
            "student_id": "S9999",
            "card_uid": "OLDCARD",
            "auth_mode": "OFFLINE_CACHE",
            "printer_queue": "M751-BW",
            "windows_job_id": 8,
            "count_source": "SPOOLER_API",
            "raw_total_pages": 2,
            "raw_pages_printed": 2,
            "raw_dm_copies": 1,
            "raw_event307_pages": None,
            "raw_duplex": "SIMPLEX",
            "raw_color_mode": "MONOCHROME",
            "raw_job_status": "COMPLETED",
            "job_accepted_at": "2026-10-06T09:05:00Z",
            "job_observed_at": "2026-10-06T09:05:02Z",
        },
    )
    assert r2.status_code == 201
    assert r2.json()["verification_status"] == "EXCEPTION_REVIEW"
    reasons = [r["reason"] for r in conn.execute("SELECT reason FROM exceptions ORDER BY exception_id;").fetchall()]
    assert reasons == ["NON_NORMAL_JOB_STATUS", "UNKNOWN_STUDENT_ID"]
