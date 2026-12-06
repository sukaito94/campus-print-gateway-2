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
    create_period,
    export_settlement_csv,
    import_allowances_csv,
    import_roster_csv,
    list_unverified_events,
    register_station,
    verify_and_post_event,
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

    p_ver = sub.add_parser("verify-event", help="Verify raw event and post confirmed charge")
    p_ver.add_argument("--db", required=True)
    p_ver.add_argument("--event-uid", required=True)
    p_ver.add_argument("--period-id", required=True)
    p_ver.add_argument("--verified-units", required=True, type=int)
    p_ver.add_argument("--policy-version", required=True)
    p_ver.add_argument("--verified-by", required=True)
    p_ver.add_argument("--method", default="OPERATOR_CONFIRMED")
    p_ver.add_argument("--notes", default=None)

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
