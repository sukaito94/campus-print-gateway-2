from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import uvicorn

from .api import create_app
from .db import connect_db, init_db
from .services import (
    AccountingError,
    add_adjustment,
    backup_sqlite_db,
    create_period,
    export_settlement_csv,
    export_unverified_csv,
    import_allowances_csv,
    import_roster_csv,
    list_exceptions,
    list_stations,
    list_unverified_events,
    register_station,
    reject_event,
    resolve_exception,
    set_station_active,
    verify_and_post_event,
    verify_batch_csv,
)


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="campus-print-accounting",
        description="CLI for metadata-only Campus Print Accounting SQLite ledger and API server",
    )
    sub = parser.add_subparsers(dest="command", required=True)

    p_init = sub.add_parser("init-db", help="Initialize SQLite database schema")
    p_init.add_argument("--db", required=True, help="Path to SQLite DB file")

    p_reg = sub.add_parser("register-station", help="Register a Windows station and output API key")
    p_reg.add_argument("--db", required=True)
    p_reg.add_argument("--station-id", required=True)
    p_reg.add_argument("--name", required=True)
    p_reg.add_argument("--api-key", default=None, help="Optional explicit API key (defaults to random)")

    p_st_list = sub.add_parser("list-stations", help="List registered stations and heartbeat status")
    p_st_list.add_argument("--db", required=True)
    p_st_list.add_argument("--stale-after-minutes", type=int, default=None)

    p_st_deact = sub.add_parser("deactivate-station", help="Deactivate station API credentials")
    p_st_deact.add_argument("--db", required=True)
    p_st_deact.add_argument("--station-id", required=True)

    p_st_act = sub.add_parser("activate-station", help="Reactivate station API credentials")
    p_st_act.add_argument("--db", required=True)
    p_st_act.add_argument("--station-id", required=True)

    p_per = sub.add_parser("create-period", help="Create an accounting period")
    p_per.add_argument("--db", required=True)
    p_per.add_argument("--period-id", required=True)
    p_per.add_argument("--starts-at", required=True, help="ISO-8601 UTC timestamp")
    p_per.add_argument("--ends-at", required=True, help="ISO-8601 UTC timestamp")

    p_ros = sub.add_parser("import-roster", help="Import student/NFC card roster CSV")
    p_ros.add_argument("--db", required=True)
    p_ros.add_argument("--csv", required=True)
    p_ros.add_argument("--period-id", default=None, help="Optional period_id when CSV has allowance_units")

    p_all = sub.add_parser("import-allowances", help="Import allowances CSV for a period")
    p_all.add_argument("--db", required=True)
    p_all.add_argument("--period-id", required=True)
    p_all.add_argument("--csv", required=True)

    p_list = sub.add_parser("list-unverified", help="List raw events pending verification or exception review")
    p_list.add_argument("--db", required=True)

    p_unv_csv = sub.add_parser("export-unverified-csv", help="Export unverified raw telemetry CSV for operator review")
    p_unv_csv.add_argument("--db", required=True)
    p_unv_csv.add_argument("--output", required=True)

    p_ver = sub.add_parser("verify-event", help="Verify raw event and post confirmed charge")
    p_ver.add_argument("--db", required=True)
    p_ver.add_argument("--event-uid", required=True)
    p_ver.add_argument("--period-id", required=True)
    p_ver.add_argument("--verified-units", required=True, type=int)
    p_ver.add_argument("--policy-version", required=True)
    p_ver.add_argument("--verified-by", required=True)
    p_ver.add_argument("--method", default="OPERATOR_CONFIRMED")
    p_ver.add_argument("--notes", default=None)

    p_vbatch = sub.add_parser("verify-batch", help="Atomically verify/reject raw events from reviewed CSV")
    p_vbatch.add_argument("--db", required=True)
    p_vbatch.add_argument("--csv", required=True)
    p_vbatch.add_argument("--verified-by", default=None, help="Default verified_by if omitted in CSV")
    p_vbatch.add_argument("--policy-version", default=None, help="Default policy_version if omitted in CSV")
    p_vbatch.add_argument("--method", default="OPERATOR_CONFIRMED")
    p_vbatch.add_argument("--dry-run", action="store_true", help="Validate batch without modifying DB")

    p_rej = sub.add_parser("reject-event", help="Reject an unverified raw event without charging")
    p_rej.add_argument("--db", required=True)
    p_rej.add_argument("--event-uid", required=True)
    p_rej.add_argument("--reason", required=True)
    p_rej.add_argument("--reviewed-by", required=True)

    p_exc_list = sub.add_parser("list-exceptions", help="List recorded exceptions")
    p_exc_list.add_argument("--db", required=True)
    p_exc_list.add_argument("--status", default="OPEN", choices=["OPEN", "RESOLVED", "ALL"])

    p_exc_res = sub.add_parser("resolve-exception", help="Mark an open exception as RESOLVED")
    p_exc_res.add_argument("--db", required=True)
    p_exc_res.add_argument("--exception-id", required=True, type=int)
    p_exc_res.add_argument("--resolution", required=True)
    p_exc_res.add_argument("--reviewed-by", required=True)

    p_adj = sub.add_parser("add-adjustment", help="Add signed manual adjustment to a student period balance")
    p_adj.add_argument("--db", required=True)
    p_adj.add_argument("--period-id", required=True)
    p_adj.add_argument("--student-id", required=True)
    p_adj.add_argument("--units", required=True, type=int)
    p_adj.add_argument("--reason", required=True)
    p_adj.add_argument("--approved-by", required=True)

    p_exp = sub.add_parser("export-settlement", help="Export period settlement CSV")
    p_exp.add_argument("--db", required=True)
    p_exp.add_argument("--period-id", required=True)
    p_exp.add_argument("--output", required=True)

    p_bak = sub.add_parser("backup-db", help="Create online SQLite backup and run integrity_check")
    p_bak.add_argument("--db", required=True)
    p_bak.add_argument("--output", required=True)

    p_srv = sub.add_parser("serve", help="Run FastAPI HTTP server")
    p_srv.add_argument("--db", required=True)
    p_srv.add_argument("--host", default="127.0.0.1")
    p_srv.add_argument("--port", type=int, default=8000)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    try:
        if args.command == "init-db":
            init_db(args.db)
            print(json.dumps({"initialized": str(Path(args.db))}))
            return 0

        if args.command == "backup-db":
            res = backup_sqlite_db(args.db, args.output)
            print(json.dumps(res))
            return 0

        if args.command == "serve":
            app = create_app(args.db)
            uvicorn.run(app, host=args.host, port=args.port, log_level="info")
            return 0

        init_db(args.db)
        conn = connect_db(args.db)
        try:
            if args.command == "register-station":
                key = register_station(conn, args.station_id, args.name, api_key=args.api_key)
                print(json.dumps({"station_id": args.station_id, "api_key": key}))
                return 0

            if args.command == "list-stations":
                items = list_stations(conn, stale_after_minutes=args.stale_after_minutes)
                print(json.dumps(items, indent=2))
                return 0

            if args.command == "deactivate-station":
                set_station_active(conn, args.station_id, False)
                print(json.dumps({"station_id": args.station_id, "is_active": False}))
                return 0

            if args.command == "activate-station":
                set_station_active(conn, args.station_id, True)
                print(json.dumps({"station_id": args.station_id, "is_active": True}))
                return 0

            if args.command == "create-period":
                create_period(conn, args.period_id, args.starts_at, args.ends_at)
                print(json.dumps({"period_id": args.period_id, "status": "created"}))
                return 0

            if args.command == "import-roster":
                res = import_roster_csv(conn, args.csv, period_id=args.period_id)
                print(json.dumps(res.__dict__))
                return 0

            if args.command == "import-allowances":
                cnt = import_allowances_csv(conn, args.period_id, args.csv)
                print(json.dumps({"period_id": args.period_id, "allowances_upserted": cnt}))
                return 0

            if args.command == "list-unverified":
                items = list_unverified_events(conn)
                print(json.dumps(items, indent=2))
                return 0

            if args.command == "export-unverified-csv":
                rows = export_unverified_csv(conn, args.output)
                print(json.dumps({"rows": len(rows), "output": args.output}))
                return 0

            if args.command == "verify-event":
                charge_id = verify_and_post_event(
                    conn,
                    event_uid=args.event_uid,
                    period_id=args.period_id,
                    verified_units=args.verified_units,
                    policy_version=args.policy_version,
                    verified_by=args.verified_by,
                    verification_method=args.method,
                    notes=args.notes,
                )
                print(json.dumps({"charge_id": charge_id, "event_uid": args.event_uid}))
                return 0

            if args.command == "verify-batch":
                res = verify_batch_csv(
                    conn,
                    csv_path=args.csv,
                    default_verified_by=args.verified_by,
                    default_policy_version=args.policy_version,
                    default_method=args.method,
                    dry_run=args.dry_run,
                )
                print(json.dumps(res))
                return 0

            if args.command == "reject-event":
                reject_event(
                    conn,
                    event_uid=args.event_uid,
                    reason=args.reason,
                    reviewed_by=args.reviewed_by,
                )
                print(json.dumps({"event_uid": args.event_uid, "verification_status": "REJECTED"}))
                return 0

            if args.command == "list-exceptions":
                items = list_exceptions(conn, status=args.status)
                print(json.dumps(items, indent=2))
                return 0

            if args.command == "resolve-exception":
                resolve_exception(
                    conn,
                    exception_id=args.exception_id,
                    resolution=args.resolution,
                    reviewed_by=args.reviewed_by,
                )
                print(json.dumps({"exception_id": args.exception_id, "status": "RESOLVED"}))
                return 0

            if args.command == "add-adjustment":
                adj_id = add_adjustment(
                    conn,
                    period_id=args.period_id,
                    student_id=args.student_id,
                    units=args.units,
                    reason=args.reason,
                    approved_by=args.approved_by,
                )
                print(json.dumps({"adjustment_id": adj_id}))
                return 0

            if args.command == "export-settlement":
                rows = export_settlement_csv(conn, args.period_id, args.output)
                print(json.dumps({"period_id": args.period_id, "rows": len(rows), "output": args.output}))
                return 0
        finally:
            conn.close()

    except AccountingError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2
    except ValueError as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 2

    return 1
