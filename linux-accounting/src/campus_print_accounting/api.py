from pathlib import Path
from typing import Annotated

from fastapi import Depends, FastAPI, Header, HTTPException, Query, status
from fastapi.responses import JSONResponse

from .db import connect_db, init_db
from .models import (
    AuthorizeRequest,
    AuthorizeResponse,
    HeartbeatAck,
    HeartbeatIn,
    RosterSnapshotResponse,
    UsageEventAck,
    UsageEventIn,
)
from .services import (
    authenticate_station,
    authorize_card,
    get_roster_snapshot,
    ingest_usage_event,
    record_heartbeat,
)


def create_app(db_path: str | Path) -> FastAPI:
    db_file = Path(db_path)
    init_db(db_file)

    app = FastAPI(
        title="Campus Print Accounting API",
        version="0.1.0",
        description="Metadata-only Linux accounting core for Windows Print Gatekeeper.",
    )
    app.state.db_path = db_file

    def get_conn():
        conn = connect_db(app.state.db_path)
        try:
            yield conn
        finally:
            conn.close()

    def require_station(
        x_station_id: Annotated[str | None, Header(alias="X-Station-Id")] = None,
        authorization: Annotated[str | None, Header(alias="Authorization")] = None,
        conn=Depends(get_conn),
    ) -> str:
        if not x_station_id or not authorization or not authorization.startswith("Bearer "):
            raise HTTPException(
                status_code=status.HTTP_401_UNAUTHORIZED,
                detail="Missing X-Station-Id or Bearer token",
            )
        token = authorization[len("Bearer ") :].strip()
        if not token or not authenticate_station(conn, x_station_id, token):
            raise HTTPException(
                status_code=status.HTTP_401_UNAUTHORIZED,
                detail="Invalid or inactive station credentials",
            )
        return x_station_id.strip()

    @app.get("/health")
    def health() -> dict[str, str]:
        return {"status": "ok"}

    @app.post("/api/v1/sessions/authorize", response_model=AuthorizeResponse)
    def post_authorize(
        req: AuthorizeRequest,
        station_id: Annotated[str, Depends(require_station)],
        conn=Depends(get_conn),
    ) -> AuthorizeResponse:
        if req.station_id != station_id:
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail="Payload station_id does not match authenticated X-Station-Id",
            )
        return authorize_card(conn, req.card_uid, period_id=req.period_id)

    @app.get("/api/v1/roster/snapshot", response_model=RosterSnapshotResponse)
    def get_roster(
        station_id: Annotated[str, Depends(require_station)],
        since_version: Annotated[int | None, Query(ge=0)] = None,
        conn=Depends(get_conn),
    ) -> RosterSnapshotResponse:
        _ = station_id
        return get_roster_snapshot(conn, since_version=since_version)

    @app.post("/api/v1/usage-events", response_model=UsageEventAck)
    def post_usage_event(
        event: UsageEventIn,
        station_id: Annotated[str, Depends(require_station)],
        conn=Depends(get_conn),
    ) -> JSONResponse:
        if event.station_id != station_id:
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail="Payload station_id does not match authenticated X-Station-Id",
            )
        http_status, ack = ingest_usage_event(conn, station_id, event)
        return JSONResponse(status_code=http_status, content=ack.model_dump(mode="json"))

    @app.post("/api/v1/stations/heartbeat", response_model=HeartbeatAck)
    def post_heartbeat(
        hb: HeartbeatIn,
        station_id: Annotated[str, Depends(require_station)],
        conn=Depends(get_conn),
    ) -> HeartbeatAck:
        if hb.station_id != station_id:
            raise HTTPException(
                status_code=status.HTTP_403_FORBIDDEN,
                detail="Payload station_id does not match authenticated X-Station-Id",
            )
        return record_heartbeat(conn, station_id, hb)

    return app
