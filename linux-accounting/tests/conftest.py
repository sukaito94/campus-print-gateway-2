from __future__ import annotations

from pathlib import Path

import pytest
from fastapi.testclient import TestClient

from campus_print_accounting.api import create_app
from campus_print_accounting.db import connect_db, init_db
from campus_print_accounting.services import create_period, register_station


@pytest.fixture()
def db_path(tmp_path: Path) -> Path:
    path = tmp_path / "accounting.db"
    init_db(path)
    return path


@pytest.fixture()
def conn(db_path: Path):
    c = connect_db(db_path)
    try:
        yield c
    finally:
        c.close()


@pytest.fixture()
def period_id(conn) -> str:
    pid = "2026-fall"
    create_period(conn, pid, "2026-09-01T00:00:00Z", "2027-02-01T00:00:00Z")
    return pid


@pytest.fixture()
def station_creds(conn) -> tuple[str, str]:
    station_id = "win-kiosk-01"
    api_key = register_station(conn, station_id, "Lab Kiosk 01")
    return station_id, api_key


@pytest.fixture()
def client(db_path: Path) -> TestClient:
    app = create_app(db_path)
    return TestClient(app)
