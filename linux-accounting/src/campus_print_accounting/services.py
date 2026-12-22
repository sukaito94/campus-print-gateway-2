from __future__ import annotations

import csv
import hashlib
import hmac
import json
import secrets
import sqlite3
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path

from .db import connect_db, normalize_utc_iso, utc_now_iso
from .models import (
    AuthorizeResponse,
    HeartbeatAck,
    HeartbeatIn,
    RosterEntryOut,
    RosterSnapshotResponse,
    UsageEventAck,
    UsageEventIn,
)


class AccountingError(Exception):
    """Base error for accounting domain operations."""


class RosterValidationError(AccountingError):
    """Raised when a roster or allowance CSV is malformed."""


class RosterConflictError(AccountingError):
    """Raised when active NFC card UID assignment conflicts with another student."""


class PeriodNotFoundError(AccountingError):
    """Raised when an accounting period does not exist."""


class VerificationError(AccountingError):
    """Raised when an event cannot be verified/posted."""


def normalize_card_uid(raw: str) -> str:
    return raw.strip().upper()


def _hash_api_key(api_key: str, salt_hex: str) -> str:
    derived = hashlib.scrypt(
        api_key.encode("utf-8"),
        salt=bytes.fromhex(salt_hex),
        n=16384,
        r=8,
        p=1,
        dklen=32,
    )
    return derived.hex()


@dataclass(frozen=True)
class RosterImportResult:
    students_created: int
    students_updated: int
    cards_assigned: int
    cards_replaced: int
    cards_revoked: int
    allowances_upserted: int
    roster_version: int


def register_station(
    conn: sqlite3.Connection,
    station_id: str,
    display_name: str,
    api_key: str | None = None,
) -> str:
    """Create or rotate a station API key; returns plaintext key once."""
    sid = station_id.strip()
    if not sid:
        raise AccountingError("station_id must not be empty")
    name = display_name.strip()
    if not name:
        raise AccountingError("display_name must not be empty")

    plaintext_key = api_key if api_key is not None else f"cpg_{secrets.token_urlsafe(32)}"
    salt_hex = secrets.token_hex(16)
    key_hash = _hash_api_key(plaintext_key, salt_hex)
    now = utc_now_iso()

    conn.execute("BEGIN IMMEDIATE;")
    try:
        conn.execute(
            """
            INSERT INTO stations(station_id, display_name, api_key_salt, api_key_hash, is_active, created_at)
            VALUES (?, ?, ?, ?, 1, ?)
            ON CONFLICT(station_id) DO UPDATE SET
                display_name = excluded.display_name,
                api_key_salt = excluded.api_key_salt,
                api_key_hash = excluded.api_key_hash,
                is_active = 1;
            """,
            (sid, name, salt_hex, key_hash, now),
        )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise
    return plaintext_key


def authenticate_station(conn: sqlite3.Connection, station_id: str, bearer_token: str) -> bool:
    row = conn.execute(
        "SELECT api_key_salt, api_key_hash, is_active FROM stations WHERE station_id = ?;",
        (station_id.strip(),),
    ).fetchone()
    if row is None or int(row["is_active"]) != 1:
        return False
    candidate_hash = _hash_api_key(bearer_token, row["api_key_salt"])
    return hmac.compare_digest(candidate_hash, row["api_key_hash"])


def create_period(conn: sqlite3.Connection, period_id: str, starts_at: str, ends_at: str) -> None:
    pid = period_id.strip()
    if not pid:
        raise AccountingError("period_id must not be empty")
    start_norm = normalize_utc_iso(starts_at)
    end_norm = normalize_utc_iso(ends_at)
    if not (start_norm < end_norm):
        raise AccountingError("starts_at must be strictly earlier than ends_at")

    conn.execute("BEGIN IMMEDIATE;")
    try:
        conn.execute(
            "INSERT INTO periods(period_id, starts_at, ends_at) VALUES (?, ?, ?);",
            (pid, start_norm, end_norm),
        )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise


def import_roster_csv(
    conn: sqlite3.Connection,
    csv_path: str | Path,
    period_id: str | None = None,
) -> RosterImportResult:
    """Import student-to-NFC card mappings atomically; student_id is the immutable PK."""
    path = Path(csv_path)
    if not path.is_file():
        raise RosterValidationError(f"Roster CSV not found: {path}")

    with path.open("r", encoding="utf-8-sig", newline="") as f:
        reader = csv.DictReader(f)
        if not reader.fieldnames:
            raise RosterValidationError("CSV file has no header row")
        fieldnames = {h.strip() for h in reader.fieldnames if h is not None}
        if "student_id" not in fieldnames or "card_uid" not in fieldnames:
            raise RosterValidationError("CSV must contain required columns: student_id, card_uid")

        parsed_rows: list[tuple[str, str, str, int | None]] = []
        seen_students: set[str] = set()
        seen_active_cards: dict[str, str] = {}

        for idx, raw_row in enumerate(reader, start=2):
            row = {(k.strip() if k else ""): (v.strip() if v is not None else "") for k, v in raw_row.items()}
            student_id = row.get("student_id", "")
            if not student_id:
                raise RosterValidationError(f"Row {idx}: student_id must not be empty")
            if student_id in seen_students:
                raise RosterValidationError(f"Row {idx}: duplicate student_id {student_id!r} in CSV")
            seen_students.add(student_id)

            status = (row.get("status") or "ACTIVE").upper()
            if status not in ("ACTIVE", "INACTIVE"):
                raise RosterValidationError(f"Row {idx}: invalid status {status!r} (expected ACTIVE or INACTIVE)")

            card_uid = normalize_card_uid(row.get("card_uid", ""))
            if status == "ACTIVE":
                if not card_uid:
                    raise RosterValidationError(f"Row {idx}: ACTIVE student {student_id!r} must have card_uid")
                if card_uid in seen_active_cards:
                    raise RosterValidationError(
                        f"Row {idx}: duplicate active card_uid {card_uid!r} (already used by {seen_active_cards[card_uid]!r})"
                    )
                seen_active_cards[card_uid] = student_id

            allowance_val: int | None = None
            raw_allowance = row.get("allowance_units", "")
            if raw_allowance != "":
                try:
                    allowance_val = int(raw_allowance)
                except ValueError as exc:
                    raise RosterValidationError(f"Row {idx}: invalid allowance_units {raw_allowance!r}") from exc
                if allowance_val < 0:
                    raise RosterValidationError(f"Row {idx}: allowance_units must be >= 0")

            parsed_rows.append((student_id, card_uid, status, allowance_val))

    if period_id is not None:
        period_id = period_id.strip()

    now = utc_now_iso()
    students_created = 0
    students_updated = 0
    cards_assigned = 0
    cards_replaced = 0
    cards_revoked = 0
    allowances_upserted = 0

    conn.execute("BEGIN IMMEDIATE;")
    try:
        conn.execute(
            "INSERT OR IGNORE INTO roster_meta(id, version, updated_at) VALUES (1, 0, ?);",
            (now,),
        )

        if period_id is not None and any(a is not None for _, _, _, a in parsed_rows):
            period_row = conn.execute("SELECT 1 FROM periods WHERE period_id = ?;", (period_id,)).fetchone()
            if period_row is None:
                raise PeriodNotFoundError(f"Period {period_id!r} not found")

        existing_students = {
            r["student_id"]: r["status"]
            for r in conn.execute("SELECT student_id, status FROM students;").fetchall()
        }
        existing_active_cards = {
            r["student_id"]: r["card_uid"]
            for r in conn.execute(
                "SELECT student_id, card_uid FROM student_cards WHERE is_active = 1;"
            ).fetchall()
        }

        # Upsert students first
        for student_id, _, status, _ in parsed_rows:
            if student_id not in existing_students:
                conn.execute(
                    "INSERT INTO students(student_id, status, created_at, updated_at) VALUES (?, ?, ?, ?);",
                    (student_id, status, now, now),
                )
                students_created += 1
            elif existing_students[student_id] != status:
                conn.execute(
                    "UPDATE students SET status = ?, updated_at = ? WHERE student_id = ?;",
                    (status, now, student_id),
                )
                students_updated += 1

        # Pass 1: revoke changed/inactive active cards before inserting new ones (prevents card-swap unique conflicts)
        students_needing_insert: list[tuple[str, str, bool]] = []
        for student_id, card_uid, status, _ in parsed_rows:
            prev_uid = existing_active_cards.get(student_id)
            if status == "INACTIVE":
                if prev_uid is not None:
                    conn.execute(
                        "UPDATE student_cards SET is_active = 0, revoked_at = ? WHERE student_id = ? AND is_active = 1;",
                        (now, student_id),
                    )
                    cards_revoked += 1
            else:
                if prev_uid is None:
                    students_needing_insert.append((student_id, card_uid, False))
                elif prev_uid != card_uid:
                    conn.execute(
                        "UPDATE student_cards SET is_active = 0, revoked_at = ? WHERE student_id = ? AND is_active = 1;",
                        (now, student_id),
                    )
                    students_needing_insert.append((student_id, card_uid, True))

        # Pass 2: verify no active conflict remains in DB, then insert new active card mappings
        for student_id, card_uid, is_replacement in students_needing_insert:
            conflict = conn.execute(
                "SELECT student_id FROM student_cards WHERE card_uid = ? AND is_active = 1 AND student_id != ?;",
                (card_uid, student_id),
            ).fetchone()
            if conflict is not None:
                raise RosterConflictError(
                    f"Card UID {card_uid!r} is already actively assigned to student {conflict['student_id']!r}"
                )
            conn.execute(
                """
                INSERT INTO student_cards(student_id, card_uid, is_active, assigned_at, revoked_at)
                VALUES (?, ?, 1, ?, NULL);
                """,
                (student_id, card_uid, now),
            )
            if is_replacement:
                cards_replaced += 1
            else:
                cards_assigned += 1

        # Pass 3: optional allowances
        if period_id is not None:
            for student_id, _, _, allowance_val in parsed_rows:
                if allowance_val is not None:
                    conn.execute(
                        """
                        INSERT INTO allowances(period_id, student_id, units, updated_at)
                        VALUES (?, ?, ?, ?)
                        ON CONFLICT(period_id, student_id) DO UPDATE SET
                            units = excluded.units,
                            updated_at = excluded.updated_at;
                        """,
                        (period_id, student_id, allowance_val, now),
                    )
                    allowances_upserted += 1

        changed = (
            students_created + students_updated + cards_assigned + cards_replaced + cards_revoked
        ) > 0
        if changed:
            conn.execute(
                "UPDATE roster_meta SET version = version + 1, updated_at = ? WHERE id = 1;",
                (now,),
            )

        version_row = conn.execute("SELECT version FROM roster_meta WHERE id = 1;").fetchone()
        roster_version = int(version_row["version"]) if version_row else 0
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise

    return RosterImportResult(
        students_created=students_created,
        students_updated=students_updated,
        cards_assigned=cards_assigned,
        cards_replaced=cards_replaced,
        cards_revoked=cards_revoked,
        allowances_upserted=allowances_upserted,
        roster_version=roster_version,
    )


def import_allowances_csv(conn: sqlite3.Connection, period_id: str, csv_path: str | Path) -> int:
    pid = period_id.strip()
    path = Path(csv_path)
    if not path.is_file():
        raise RosterValidationError(f"Allowances CSV not found: {path}")

    with path.open("r", encoding="utf-8-sig", newline="") as f:
        reader = csv.DictReader(f)
        if not reader.fieldnames:
            raise RosterValidationError("CSV file has no header row")
        fieldnames = {h.strip() for h in reader.fieldnames if h is not None}
        unit_col = "allowance_units" if "allowance_units" in fieldnames else "units"
        if "student_id" not in fieldnames or unit_col not in fieldnames:
            raise RosterValidationError("CSV must contain student_id and allowance_units (or units)")

        entries: list[tuple[str, int]] = []
        for idx, raw_row in enumerate(reader, start=2):
            row = {(k.strip() if k else ""): (v.strip() if v is not None else "") for k, v in raw_row.items()}
            sid = row.get("student_id", "")
            if not sid:
                raise RosterValidationError(f"Row {idx}: empty student_id")
            try:
                units = int(row[unit_col])
            except ValueError as exc:
                raise RosterValidationError(f"Row {idx}: invalid units {row[unit_col]!r}") from exc
            if units < 0:
                raise RosterValidationError(f"Row {idx}: units must be >= 0")
            entries.append((sid, units))

    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        if conn.execute("SELECT 1 FROM periods WHERE period_id = ?;", (pid,)).fetchone() is None:
            raise PeriodNotFoundError(f"Period {pid!r} not found")
        for sid, units in entries:
            if conn.execute("SELECT 1 FROM students WHERE student_id = ?;", (sid,)).fetchone() is None:
                raise RosterValidationError(f"Student {sid!r} not found in students table")
            conn.execute(
                """
                INSERT INTO allowances(period_id, student_id, units, updated_at)
                VALUES (?, ?, ?, ?)
                ON CONFLICT(period_id, student_id) DO UPDATE SET
                    units = excluded.units,
                    updated_at = excluded.updated_at;
                """,
                (pid, sid, units, now),
            )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise
    return len(entries)


def _resolve_target_period(conn: sqlite3.Connection, explicit_period_id: str | None) -> str | None:
    if explicit_period_id:
        row = conn.execute(
            "SELECT period_id FROM periods WHERE period_id = ?;",
            (explicit_period_id,),
        ).fetchone()
        return row["period_id"] if row else None

    now = utc_now_iso()
    active_row = conn.execute(
        "SELECT period_id FROM periods WHERE starts_at <= ? AND ? < ends_at ORDER BY starts_at DESC LIMIT 1;",
        (now, now),
    ).fetchone()
    if active_row is not None:
        return str(active_row["period_id"])

    latest_row = conn.execute(
        "SELECT period_id FROM periods ORDER BY ends_at DESC LIMIT 1;",
    ).fetchone()
    return str(latest_row["period_id"]) if latest_row else None


def authorize_card(
    conn: sqlite3.Connection,
    card_uid: str,
    period_id: str | None = None,
) -> AuthorizeResponse:
    """Authorize card for printing. Negative or zero balance NEVER blocks printing."""
    norm_uid = normalize_card_uid(card_uid)
    meta = conn.execute("SELECT version FROM roster_meta WHERE id = 1;").fetchone()
    roster_version = int(meta["version"]) if meta else 0

    row = conn.execute(
        """
        SELECT s.student_id, s.status
        FROM student_cards sc
        JOIN students s ON s.student_id = sc.student_id
        WHERE sc.card_uid = ? AND sc.is_active = 1;
        """,
        (norm_uid,),
    ).fetchone()

    if row is None:
        return AuthorizeResponse(
            allowed=False,
            reason="UNKNOWN_CARD",
            card_uid=norm_uid,
            roster_version=roster_version,
        )

    student_id = str(row["student_id"])
    if row["status"] != "ACTIVE":
        return AuthorizeResponse(
            allowed=False,
            reason="STUDENT_INACTIVE",
            student_id=student_id,
            card_uid=norm_uid,
            roster_version=roster_version,
        )

    resolved_period = _resolve_target_period(conn, period_id)
    confirmed_balance = 0
    overage_units = 0
    if resolved_period is not None:
        bal_row = conn.execute(
            "SELECT confirmed_balance, overage_units FROM balances WHERE period_id = ? AND student_id = ?;",
            (resolved_period, student_id),
        ).fetchone()
        if bal_row is not None:
            confirmed_balance = int(bal_row["confirmed_balance"])
            overage_units = int(bal_row["overage_units"])

    return AuthorizeResponse(
        allowed=True,
        reason="AUTHORIZED",
        student_id=student_id,
        card_uid=norm_uid,
        period_id=resolved_period,
        confirmed_balance=confirmed_balance,
        overage_units=overage_units,
        negative_balance_permitted=True,
        roster_version=roster_version,
    )


def get_roster_snapshot(conn: sqlite3.Connection, since_version: int | None = None) -> RosterSnapshotResponse:
    meta = conn.execute("SELECT version, updated_at FROM roster_meta WHERE id = 1;").fetchone()
    version = int(meta["version"]) if meta else 0
    updated_at = str(meta["updated_at"]) if meta else utc_now_iso()

    # Exact match only: after a DB restore the server version can be LOWER than a station's cached
    # version, and the station must then receive the full snapshot instead of keeping a stale cache.
    if since_version is not None and since_version == version:
        return RosterSnapshotResponse(
            roster_version=version,
            updated_at=updated_at,
            unchanged=True,
            entries=[],
        )

    rows = conn.execute(
        """
        SELECT s.student_id, sc.card_uid, s.status
        FROM student_cards sc
        JOIN students s ON s.student_id = sc.student_id
        WHERE sc.is_active = 1 AND s.status = 'ACTIVE'
        ORDER BY s.student_id;
        """
    ).fetchall()
    entries = [
        RosterEntryOut(
            student_id=str(r["student_id"]),
            card_uid=str(r["card_uid"]),
            status=r["status"],
        )
        for r in rows
    ]
    return RosterSnapshotResponse(
        roster_version=version,
        updated_at=updated_at,
        unchanged=False,
        entries=entries,
    )


def _compute_event_payload_sha256(event: UsageEventIn) -> str:
    canonical = {
        "event_uid": event.event_uid,
        "station_id": event.station_id,
        "session_id": event.session_id,
        "student_id": event.student_id,
        "card_uid": normalize_card_uid(event.card_uid),
        "auth_mode": event.auth_mode,
        "printer_queue": event.printer_queue,
        "windows_job_id": event.windows_job_id,
        "count_source": event.count_source,
        "raw_total_pages": event.raw_total_pages,
        "raw_pages_printed": event.raw_pages_printed,
        "raw_dm_copies": event.raw_dm_copies,
        "raw_event307_pages": event.raw_event307_pages,
        "raw_duplex": event.raw_duplex,
        "raw_color_mode": event.raw_color_mode,
        "raw_job_status": event.raw_job_status,
        "job_accepted_at": event.normalized_accepted_utc(),
        "job_observed_at": event.normalized_observed_utc(),
    }
    encoded = json.dumps(canonical, sort_keys=True, separators=(",", ":")).encode("utf-8")
    return hashlib.sha256(encoded).hexdigest()


def ingest_usage_event(
    conn: sqlite3.Connection,
    station_id: str,
    event: UsageEventIn,
) -> tuple[int, UsageEventAck]:
    """
    Idempotently store raw Windows print telemetry.
    Never converts raw counts into confirmed_charges automatically.
    """
    payload_sha256 = _compute_event_payload_sha256(event)
    norm_card = normalize_card_uid(event.card_uid)
    accepted_utc = event.normalized_accepted_utc()
    observed_utc = event.normalized_observed_utc()
    now = utc_now_iso()

    conn.execute("BEGIN IMMEDIATE;")
    try:
        existing = conn.execute(
            "SELECT payload_sha256, verification_status FROM raw_print_events WHERE event_uid = ?;",
            (event.event_uid,),
        ).fetchone()

        if existing is not None:
            if existing["payload_sha256"] == payload_sha256:
                conn.execute("COMMIT;")
                return (
                    200,
                    UsageEventAck(
                        event_uid=event.event_uid,
                        outcome="duplicate_ignored",
                        verification_status=existing["verification_status"],
                        confirmed_charge_created=False,
                        detail="Identical event_uid already recorded; ignored idempotently.",
                    ),
                )

            conn.execute(
                """
                INSERT INTO exceptions(event_uid, station_id, reason, details_json, status, created_at)
                VALUES (?, ?, 'CONFLICTING_DUPLICATE_EVENT', ?, 'OPEN', ?);
                """,
                (
                    event.event_uid,
                    station_id,
                    json.dumps(
                        {
                            "existing_sha256": existing["payload_sha256"],
                            "incoming_sha256": payload_sha256,
                        },
                        sort_keys=True,
                    ),
                    now,
                ),
            )
            conn.execute("COMMIT;")
            return (
                409,
                UsageEventAck(
                    event_uid=event.event_uid,
                    outcome="conflicting_duplicate",
                    verification_status=existing["verification_status"],
                    confirmed_charge_created=False,
                    detail="Conflicting payload for existing event_uid; exception opened for review.",
                ),
            )

        student_exists = (
            conn.execute("SELECT 1 FROM students WHERE student_id = ?;", (event.student_id,)).fetchone()
            is not None
        )
        status_upper = event.raw_job_status.upper()
        abnormal_status = any(
            marker in status_upper
            for marker in ("INTERRUPTED", "ERROR", "CANCEL", "RESTART")
        )

        exception_reason: str | None = None
        if not student_exists:
            verification_status = "EXCEPTION_REVIEW"
            exception_reason = "UNKNOWN_STUDENT_ID"
        elif abnormal_status:
            verification_status = "EXCEPTION_REVIEW"
            exception_reason = "NON_NORMAL_JOB_STATUS"
        else:
            verification_status = "PENDING_VERIFICATION"

        conn.execute(
            """
            INSERT INTO raw_print_events(
                event_uid, payload_sha256, station_id, session_id, student_id, card_uid,
                auth_mode, printer_queue, windows_job_id, count_source,
                raw_total_pages, raw_pages_printed, raw_dm_copies, raw_event307_pages,
                raw_duplex, raw_color_mode, raw_job_status,
                job_accepted_at, job_observed_at, received_at, verification_status
            )
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);
            """,
            (
                event.event_uid,
                payload_sha256,
                event.station_id,
                event.session_id,
                event.student_id,
                norm_card,
                event.auth_mode,
                event.printer_queue,
                event.windows_job_id,
                event.count_source,
                event.raw_total_pages,
                event.raw_pages_printed,
                event.raw_dm_copies,
                event.raw_event307_pages,
                event.raw_duplex,
                event.raw_color_mode,
                event.raw_job_status,
                accepted_utc,
                observed_utc,
                now,
                verification_status,
            ),
        )

        if exception_reason is not None:
            conn.execute(
                """
                INSERT INTO exceptions(event_uid, station_id, reason, details_json, status, created_at)
                VALUES (?, ?, ?, ?, 'OPEN', ?);
                """,
                (
                    event.event_uid,
                    station_id,
                    exception_reason,
                    json.dumps(
                        {
                            "student_id": event.student_id,
                            "raw_job_status": event.raw_job_status,
                            "count_source": event.count_source,
                        },
                        sort_keys=True,
                    ),
                    now,
                ),
            )

        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise

    return (
        201,
        UsageEventAck(
            event_uid=event.event_uid,
            outcome="accepted_unverified",
            verification_status=verification_status,
            confirmed_charge_created=False,
            detail="Raw telemetry recorded; confirmed charge requires explicit verification.",
        ),
    )


def record_heartbeat(conn: sqlite3.Connection, station_id: str, hb: HeartbeatIn) -> HeartbeatAck:
    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        conn.execute(
            """
            UPDATE stations
            SET last_seen_at = ?, last_state = ?, pending_outbox_count = ?
            WHERE station_id = ?;
            """,
            (now, hb.gatekeeper_state, hb.pending_outbox_count, station_id),
        )
        meta = conn.execute("SELECT version FROM roster_meta WHERE id = 1;").fetchone()
        version = int(meta["version"]) if meta else 0
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise
    return HeartbeatAck(station_id=station_id, recorded_at=now, roster_version=version)


def list_unverified_events(conn: sqlite3.Connection) -> list[dict]:
    rows = conn.execute(
        """
        SELECT event_uid, station_id, student_id, auth_mode, printer_queue, windows_job_id,
               count_source, raw_total_pages, raw_pages_printed, raw_dm_copies, raw_event307_pages,
               raw_duplex, raw_color_mode, raw_job_status, job_accepted_at, verification_status
        FROM raw_print_events
        WHERE verification_status IN ('PENDING_VERIFICATION', 'EXCEPTION_REVIEW')
        ORDER BY job_accepted_at ASC, event_uid ASC;
        """
    ).fetchall()
    return [dict(r) for r in rows]


def _ensure_event_in_period(conn: sqlite3.Connection, event_uid: str, period_id: str, row_label: str = "") -> None:
    """Refuse to post a charge into a period whose window does not contain the job's acceptance time."""
    row = conn.execute(
        """
        SELECT r.job_accepted_at, p.starts_at, p.ends_at
        FROM raw_print_events r, periods p
        WHERE r.event_uid = ? AND p.period_id = ?;
        """,
        (event_uid, period_id),
    ).fetchone()
    if row is None:
        return  # missing event/period is reported by the caller
    accepted = str(row["job_accepted_at"])
    if not (str(row["starts_at"]) <= accepted < str(row["ends_at"])):
        raise VerificationError(
            f"{row_label}event {event_uid!r} was accepted at {accepted}, outside period {period_id!r} "
            f"[{row['starts_at']}, {row['ends_at']}); post it to the matching period or use an adjustment"
        )


def verify_and_post_event(
    conn: sqlite3.Connection,
    event_uid: str,
    period_id: str,
    verified_units: int,
    policy_version: str,
    verified_by: str,
    verification_method: str = "OPERATOR_CONFIRMED",
    notes: str | None = None,
) -> int:
    """Explicitly post verified billable units for a raw print event into confirmed_charges."""
    if verified_units < 0:
        raise VerificationError("verified_units must be >= 0")

    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        raw_row = conn.execute(
            "SELECT event_uid, student_id, verification_status FROM raw_print_events WHERE event_uid = ?;",
            (event_uid,),
        ).fetchone()
        if raw_row is None:
            raise VerificationError(f"Raw event {event_uid!r} not found")
        if raw_row["verification_status"] not in ("PENDING_VERIFICATION", "EXCEPTION_REVIEW"):
            raise VerificationError(
                f"Event {event_uid!r} has status {raw_row['verification_status']!r} and cannot be posted"
            )

        already = conn.execute(
            "SELECT 1 FROM confirmed_charges WHERE event_uid = ?;",
            (event_uid,),
        ).fetchone()
        if already is not None:
            raise VerificationError(f"Confirmed charge already exists for event {event_uid!r}")

        student_id = str(raw_row["student_id"])
        if conn.execute("SELECT 1 FROM students WHERE student_id = ?;", (student_id,)).fetchone() is None:
            raise VerificationError(
                f"Cannot post charge: student_id {student_id!r} does not exist in students table"
            )
        if conn.execute("SELECT 1 FROM periods WHERE period_id = ?;", (period_id,)).fetchone() is None:
            raise PeriodNotFoundError(f"Period {period_id!r} not found")
        _ensure_event_in_period(conn, event_uid, period_id)

        cur = conn.execute(
            """
            INSERT INTO confirmed_charges(
                event_uid, period_id, student_id, verified_units,
                policy_version, verification_method, verified_by, verified_at, notes
            )
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);
            """,
            (
                event_uid,
                period_id,
                student_id,
                verified_units,
                policy_version,
                verification_method,
                verified_by,
                now,
                notes,
            ),
        )
        charge_id = int(cur.lastrowid)

        conn.execute(
            "UPDATE raw_print_events SET verification_status = 'VERIFIED_POSTED' WHERE event_uid = ?;",
            (event_uid,),
        )
        conn.execute(
            """
            UPDATE exceptions
            SET status = 'RESOLVED',
                resolution = ?,
                reviewed_by = ?,
                reviewed_at = ?
            WHERE event_uid = ?
              AND status = 'OPEN'
              AND reason IN ('NON_NORMAL_JOB_STATUS', 'UNKNOWN_STUDENT_ID');
            """,
            (
                f"Verified into confirmed_charges#{charge_id} ({verified_units} units)",
                verified_by,
                now,
                event_uid,
            ),
        )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise
    return charge_id


def add_adjustment(
    conn: sqlite3.Connection,
    period_id: str,
    student_id: str,
    units: int,
    reason: str,
    approved_by: str,
) -> int:
    if not reason.strip():
        raise AccountingError("Adjustment reason must not be empty")
    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        if conn.execute("SELECT 1 FROM periods WHERE period_id = ?;", (period_id,)).fetchone() is None:
            raise PeriodNotFoundError(f"Period {period_id!r} not found")
        if conn.execute("SELECT 1 FROM students WHERE student_id = ?;", (student_id,)).fetchone() is None:
            raise AccountingError(f"Student {student_id!r} not found")
        cur = conn.execute(
            """
            INSERT INTO adjustments(period_id, student_id, units, reason, approved_by, approved_at)
            VALUES (?, ?, ?, ?, ?, ?);
            """,
            (period_id, student_id, units, reason.strip(), approved_by.strip(), now),
        )
        adj_id = int(cur.lastrowid)
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise
    return adj_id


def export_settlement_csv(
    conn: sqlite3.Connection,
    period_id: str,
    output_path: str | Path,
) -> list[dict[str, str | int]]:
    """Export period settlement report keeping unverified counts strictly separate from confirmed balances."""
    period = conn.execute(
        "SELECT period_id, starts_at, ends_at FROM periods WHERE period_id = ?;",
        (period_id,),
    ).fetchone()
    if period is None:
        raise PeriodNotFoundError(f"Period {period_id!r} not found")

    starts_at = str(period["starts_at"])
    ends_at = str(period["ends_at"])

    student_statuses = {
        str(r["student_id"]): str(r["status"])
        for r in conn.execute("SELECT student_id, status FROM students;").fetchall()
    }
    balance_rows = {
        str(r["student_id"]): dict(r)
        for r in conn.execute(
            """
            SELECT student_id, allowance, confirmed_used, adjusted, confirmed_balance, overage_units
            FROM balances
            WHERE period_id = ?;
            """,
            (period_id,),
        ).fetchall()
    }
    pending_rows = conn.execute(
        """
        SELECT
            student_id,
            SUM(CASE WHEN verification_status IN ('PENDING_VERIFICATION', 'EXCEPTION_REVIEW') THEN 1 ELSE 0 END) AS unverified_cnt,
            SUM(CASE WHEN verification_status = 'EXCEPTION_REVIEW' THEN 1 ELSE 0 END) AS exception_cnt
        FROM raw_print_events
        WHERE job_accepted_at >= ? AND job_accepted_at < ?
        GROUP BY student_id;
        """,
        (starts_at, ends_at),
    ).fetchall()
    pending_by_student = {
        str(r["student_id"]): (int(r["unverified_cnt"] or 0), int(r["exception_cnt"] or 0))
        for r in pending_rows
    }

    all_student_ids = sorted(
        set(student_statuses.keys()) | set(balance_rows.keys()) | set(pending_by_student.keys())
    )

    out_rows: list[dict[str, str | int]] = []
    for sid in all_student_ids:
        bal = balance_rows.get(sid)
        allowance = int(bal["allowance"]) if bal else 0
        confirmed_used = int(bal["confirmed_used"]) if bal else 0
        adjusted = int(bal["adjusted"]) if bal else 0
        confirmed_balance = int(bal["confirmed_balance"]) if bal else 0
        overage = int(bal["overage_units"]) if bal else 0
        unverified_cnt, exception_cnt = pending_by_student.get(sid, (0, 0))
        out_rows.append(
            {
                "period_id": period_id,
                "student_id": sid,
                "student_status": student_statuses.get(sid, "UNKNOWN"),
                "allowance_units": allowance,
                "confirmed_used_units": confirmed_used,
                "adjustment_units": adjusted,
                "confirmed_balance_units": confirmed_balance,
                "overage_units": overage,
                "unverified_event_count": unverified_cnt,
                "exception_event_count": exception_cnt,
                "has_pending_unverified": "true" if unverified_cnt > 0 else "false",
            }
        )

    out = Path(output_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    fieldnames = [
        "period_id",
        "student_id",
        "student_status",
        "allowance_units",
        "confirmed_used_units",
        "adjustment_units",
        "confirmed_balance_units",
        "overage_units",
        "unverified_event_count",
        "exception_event_count",
        "has_pending_unverified",
    ]
    with out.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(out_rows)

    return out_rows


def list_stations(conn: sqlite3.Connection, stale_after_minutes: int | None = None) -> list[dict]:
    if stale_after_minutes is not None and stale_after_minutes < 0:
        raise AccountingError("stale_after_minutes must be >= 0")

    rows = conn.execute(
        """
        SELECT station_id, display_name, is_active, last_seen_at, last_state,
               pending_outbox_count, created_at
        FROM stations
        ORDER BY station_id ASC;
        """
    ).fetchall()

    now_dt = datetime.now(timezone.utc)
    result: list[dict] = []
    for r in rows:
        item = {
            "station_id": str(r["station_id"]),
            "display_name": str(r["display_name"]),
            "is_active": bool(int(r["is_active"])),
            "last_seen_at": r["last_seen_at"],
            "last_state": r["last_state"],
            "pending_outbox_count": r["pending_outbox_count"],
            "created_at": str(r["created_at"]),
        }
        if stale_after_minutes is not None:
            last_seen = r["last_seen_at"]
            if not last_seen:
                item["is_stale"] = True
            else:
                seen_dt = datetime.fromisoformat(str(last_seen).replace("Z", "+00:00"))
                item["is_stale"] = (now_dt - seen_dt) >= timedelta(minutes=stale_after_minutes)
        result.append(item)
    return result


def set_station_active(conn: sqlite3.Connection, station_id: str, is_active: bool) -> None:
    sid = station_id.strip()
    if not sid:
        raise AccountingError("station_id must not be empty")

    conn.execute("BEGIN IMMEDIATE;")
    try:
        cur = conn.execute(
            "UPDATE stations SET is_active = ? WHERE station_id = ?;",
            (1 if is_active else 0, sid),
        )
        if cur.rowcount == 0:
            raise AccountingError(f"Station {sid!r} not found")
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise


def list_exceptions(conn: sqlite3.Connection, status: str = "OPEN") -> list[dict]:
    norm_status = status.strip().upper()
    if norm_status not in ("OPEN", "RESOLVED", "ALL"):
        raise AccountingError("status must be OPEN, RESOLVED, or ALL")

    if norm_status == "ALL":
        rows = conn.execute(
            """
            SELECT exception_id, event_uid, station_id, reason, details_json,
                   status, created_at, resolution, reviewed_by, reviewed_at
            FROM exceptions
            ORDER BY created_at ASC, exception_id ASC;
            """
        ).fetchall()
    else:
        rows = conn.execute(
            """
            SELECT exception_id, event_uid, station_id, reason, details_json,
                   status, created_at, resolution, reviewed_by, reviewed_at
            FROM exceptions
            WHERE status = ?
            ORDER BY created_at ASC, exception_id ASC;
            """,
            (norm_status,),
        ).fetchall()
    return [dict(r) for r in rows]


def resolve_exception(
    conn: sqlite3.Connection,
    exception_id: int,
    resolution: str,
    reviewed_by: str,
) -> None:
    res_text = resolution.strip()
    reviewer = reviewed_by.strip()
    if not res_text:
        raise AccountingError("resolution must not be empty")
    if not reviewer:
        raise AccountingError("reviewed_by must not be empty")

    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        row = conn.execute(
            "SELECT status FROM exceptions WHERE exception_id = ?;",
            (exception_id,),
        ).fetchone()
        if row is None:
            raise AccountingError(f"Exception #{exception_id} not found")
        if row["status"] != "OPEN":
            raise AccountingError(f"Exception #{exception_id} is already {row['status']}")

        conn.execute(
            """
            UPDATE exceptions
            SET status = 'RESOLVED', resolution = ?, reviewed_by = ?, reviewed_at = ?
            WHERE exception_id = ?;
            """,
            (res_text, reviewer, now, exception_id),
        )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise


def reject_event(
    conn: sqlite3.Connection,
    event_uid: str,
    reason: str,
    reviewed_by: str,
) -> None:
    reason_text = reason.strip()
    reviewer = reviewed_by.strip()
    if not reason_text:
        raise VerificationError("Rejection reason must not be empty")
    if not reviewer:
        raise VerificationError("reviewed_by must not be empty")

    now = utc_now_iso()
    conn.execute("BEGIN IMMEDIATE;")
    try:
        raw_row = conn.execute(
            "SELECT verification_status FROM raw_print_events WHERE event_uid = ?;",
            (event_uid,),
        ).fetchone()
        if raw_row is None:
            raise VerificationError(f"Raw event {event_uid!r} not found")
        if raw_row["verification_status"] not in ("PENDING_VERIFICATION", "EXCEPTION_REVIEW"):
            raise VerificationError(
                f"Event {event_uid!r} has status {raw_row['verification_status']!r} and cannot be rejected"
            )
        if conn.execute("SELECT 1 FROM confirmed_charges WHERE event_uid = ?;", (event_uid,)).fetchone() is not None:
            raise VerificationError(f"Event {event_uid!r} already has a confirmed charge")

        conn.execute(
            "UPDATE raw_print_events SET verification_status = 'REJECTED' WHERE event_uid = ?;",
            (event_uid,),
        )
        conn.execute(
            """
            UPDATE exceptions
            SET status = 'RESOLVED',
                resolution = ?,
                reviewed_by = ?,
                reviewed_at = ?
            WHERE event_uid = ? AND status = 'OPEN';
            """,
            (f"Event rejected: {reason_text}", reviewer, now, event_uid),
        )
        conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise


def export_unverified_csv(conn: sqlite3.Connection, output_path: str | Path) -> list[dict]:
    """Export raw unverified/exception events with blank review columns; never invents computed charges."""
    rows = list_unverified_events(conn)
    out = Path(output_path)
    out.parent.mkdir(parents=True, exist_ok=True)
    fieldnames = [
        "event_uid",
        "station_id",
        "student_id",
        "auth_mode",
        "printer_queue",
        "windows_job_id",
        "count_source",
        "raw_total_pages",
        "raw_pages_printed",
        "raw_dm_copies",
        "raw_event307_pages",
        "raw_duplex",
        "raw_color_mode",
        "raw_job_status",
        "job_accepted_at",
        "verification_status",
        "period_id",
        "verified_units",
        "policy_version",
        "verified_by",
        "action",
        "notes",
    ]
    csv_rows: list[dict] = []
    for r in rows:
        item = dict(r)
        item["period_id"] = ""
        item["verified_units"] = ""
        item["policy_version"] = ""
        item["verified_by"] = ""
        item["action"] = ""
        item["notes"] = ""
        csv_rows.append(item)

    with out.open("w", encoding="utf-8", newline="") as f:
        writer = csv.DictWriter(f, fieldnames=fieldnames)
        writer.writeheader()
        writer.writerows(csv_rows)
    return csv_rows


def verify_batch_csv(
    conn: sqlite3.Connection,
    csv_path: str | Path,
    default_verified_by: str | None = None,
    default_policy_version: str | None = None,
    default_method: str = "OPERATOR_CONFIRMED",
    dry_run: bool = False,
) -> dict[str, bool | int]:
    """
    Atomically verify and/or reject raw print events from an operator-reviewed CSV.
    Never infers verified_units from raw_total_pages * raw_dm_copies.
    """
    path = Path(csv_path)
    if not path.is_file():
        raise VerificationError(f"Batch verification CSV not found: {path}")

    with path.open("r", encoding="utf-8-sig", newline="") as f:
        reader = csv.DictReader(f)
        if not reader.fieldnames:
            raise VerificationError("Batch CSV has no header row")
        fieldnames = {h.strip() for h in reader.fieldnames if h is not None}
        if "event_uid" not in fieldnames:
            raise VerificationError("Batch CSV must contain required column: event_uid")

        ops: list[dict] = []
        seen_uids: set[str] = set()
        skipped = 0

        for idx, raw_row in enumerate(reader, start=2):
            row = {(k.strip() if k else ""): (v.strip() if v is not None else "") for k, v in raw_row.items()}
            event_uid = row.get("event_uid", "")
            if not event_uid:
                raise VerificationError(f"Row {idx}: event_uid must not be empty")

            action = (row.get("action") or "VERIFY").upper()
            if action not in ("VERIFY", "REJECT", "SKIP"):
                raise VerificationError(f"Row {idx}: invalid action {action!r} (expected VERIFY, REJECT, or SKIP)")

            if action == "SKIP":
                skipped += 1
                continue

            if event_uid in seen_uids:
                raise VerificationError(f"Row {idx}: duplicate event_uid {event_uid!r} in batch CSV")
            seen_uids.add(event_uid)

            if action == "VERIFY":
                period_id = row.get("period_id", "")
                if not period_id:
                    raise VerificationError(f"Row {idx}: VERIFY row for {event_uid!r} requires period_id")

                raw_units = row.get("verified_units", "")
                if not raw_units:
                    raise VerificationError(
                        f"Row {idx}: VERIFY row for {event_uid!r} requires explicit verified_units "
                        "(or set action=SKIP)"
                    )
                try:
                    units = int(raw_units)
                except ValueError as exc:
                    raise VerificationError(f"Row {idx}: invalid verified_units {raw_units!r}") from exc
                if units < 0:
                    raise VerificationError(f"Row {idx}: verified_units must be >= 0")

                policy_ver = row.get("policy_version") or (default_policy_version or "")
                verified_by = row.get("verified_by") or (default_verified_by or "")
                method = row.get("verification_method") or default_method
                if not policy_ver.strip():
                    raise VerificationError(f"Row {idx}: policy_version is required")
                if not verified_by.strip():
                    raise VerificationError(f"Row {idx}: verified_by is required")

                ops.append(
                    {
                        "action": "VERIFY",
                        "row": idx,
                        "event_uid": event_uid,
                        "period_id": period_id,
                        "verified_units": units,
                        "policy_version": policy_ver.strip(),
                        "verified_by": verified_by.strip(),
                        "verification_method": method.strip(),
                        "notes": row.get("notes") or None,
                    }
                )
            else:
                reason = row.get("notes") or row.get("reason") or ""
                reviewed_by = row.get("verified_by") or row.get("reviewed_by") or (default_verified_by or "")
                if not reason.strip():
                    raise VerificationError(f"Row {idx}: REJECT row for {event_uid!r} requires notes/reason")
                if not reviewed_by.strip():
                    raise VerificationError(f"Row {idx}: REJECT row for {event_uid!r} requires verified_by/reviewed_by")
                ops.append(
                    {
                        "action": "REJECT",
                        "row": idx,
                        "event_uid": event_uid,
                        "reason": reason.strip(),
                        "reviewed_by": reviewed_by.strip(),
                    }
                )

    now = utc_now_iso()
    verified_count = 0
    rejected_count = 0
    total_verified_units = 0

    conn.execute("BEGIN IMMEDIATE;")
    try:
        for op in ops:
            event_uid = op["event_uid"]
            raw_row = conn.execute(
                "SELECT student_id, verification_status FROM raw_print_events WHERE event_uid = ?;",
                (event_uid,),
            ).fetchone()
            if raw_row is None:
                raise VerificationError(f"Row {op['row']}: raw event {event_uid!r} not found")
            if raw_row["verification_status"] not in ("PENDING_VERIFICATION", "EXCEPTION_REVIEW"):
                raise VerificationError(
                    f"Row {op['row']}: event {event_uid!r} has status {raw_row['verification_status']!r}"
                )
            if conn.execute("SELECT 1 FROM confirmed_charges WHERE event_uid = ?;", (event_uid,)).fetchone() is not None:
                raise VerificationError(f"Row {op['row']}: event {event_uid!r} already has a confirmed charge")

            if op["action"] == "VERIFY":
                student_id = str(raw_row["student_id"])
                if conn.execute("SELECT 1 FROM students WHERE student_id = ?;", (student_id,)).fetchone() is None:
                    raise VerificationError(
                        f"Row {op['row']}: student_id {student_id!r} does not exist in students table"
                    )
                if conn.execute("SELECT 1 FROM periods WHERE period_id = ?;", (op["period_id"],)).fetchone() is None:
                    raise PeriodNotFoundError(f"Row {op['row']}: period {op['period_id']!r} not found")
                _ensure_event_in_period(conn, event_uid, op["period_id"], row_label=f"Row {op['row']}: ")

                if not dry_run:
                    cur = conn.execute(
                        """
                        INSERT INTO confirmed_charges(
                            event_uid, period_id, student_id, verified_units,
                            policy_version, verification_method, verified_by, verified_at, notes
                        )
                        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?);
                        """,
                        (
                            event_uid,
                            op["period_id"],
                            student_id,
                            op["verified_units"],
                            op["policy_version"],
                            op["verification_method"],
                            op["verified_by"],
                            now,
                            op["notes"],
                        ),
                    )
                    charge_id = int(cur.lastrowid)
                    conn.execute(
                        "UPDATE raw_print_events SET verification_status = 'VERIFIED_POSTED' WHERE event_uid = ?;",
                        (event_uid,),
                    )
                    conn.execute(
                        """
                        UPDATE exceptions
                        SET status = 'RESOLVED',
                            resolution = ?,
                            reviewed_by = ?,
                            reviewed_at = ?
                        WHERE event_uid = ?
                          AND status = 'OPEN'
                          AND reason IN ('NON_NORMAL_JOB_STATUS', 'UNKNOWN_STUDENT_ID');
                        """,
                        (
                            f"Batch verified into confirmed_charges#{charge_id} ({op['verified_units']} units)",
                            op["verified_by"],
                            now,
                            event_uid,
                        ),
                    )
                verified_count += 1
                total_verified_units += op["verified_units"]
            else:
                if not dry_run:
                    conn.execute(
                        "UPDATE raw_print_events SET verification_status = 'REJECTED' WHERE event_uid = ?;",
                        (event_uid,),
                    )
                    conn.execute(
                        """
                        UPDATE exceptions
                        SET status = 'RESOLVED',
                            resolution = ?,
                            reviewed_by = ?,
                            reviewed_at = ?
                        WHERE event_uid = ? AND status = 'OPEN';
                        """,
                        (f"Batch rejected: {op['reason']}", op["reviewed_by"], now, event_uid),
                    )
                rejected_count += 1

        if dry_run:
            conn.execute("ROLLBACK;")
        else:
            conn.execute("COMMIT;")
    except Exception:
        if conn.in_transaction:
            conn.execute("ROLLBACK;")
        raise

    return {
        "dry_run": dry_run,
        "verified": verified_count,
        "rejected": rejected_count,
        "skipped": skipped,
        "total_verified_units": total_verified_units,
    }


def backup_sqlite_db(db_path: str | Path, output_path: str | Path) -> dict[str, str | int]:
    """Perform online SQLite backup (WAL-safe) and verify integrity_check == ok."""
    src = Path(db_path)
    if not src.is_file():
        raise AccountingError(f"Source SQLite DB not found: {src}")

    dst = Path(output_path)
    dst.parent.mkdir(parents=True, exist_ok=True)
    tmp_dst = dst.with_name(f".{dst.name}.tmp.{secrets.token_hex(4)}")

    try:
        src_conn = connect_db(src)
        dst_conn = sqlite3.connect(str(tmp_dst))
        try:
            src_conn.backup(dst_conn)
        finally:
            dst_conn.close()
            src_conn.close()

        verify_conn = sqlite3.connect(f"file:{tmp_dst}?mode=ro", uri=True)
        try:
            chk = verify_conn.execute("PRAGMA integrity_check;").fetchone()
            status = str(chk[0]) if chk else "unknown"
        finally:
            verify_conn.close()
        if status.lower() != "ok":
            raise AccountingError(f"Backup SQLite integrity_check failed: {status}")

        tmp_dst.replace(dst)
    except BaseException:
        tmp_dst.unlink(missing_ok=True)
        raise
    return {
        "source": str(src),
        "backup": str(dst),
        "integrity_check": "ok",
        "size_bytes": dst.stat().st_size,
    }

