from __future__ import annotations

from datetime import datetime
from typing import Literal

from pydantic import BaseModel, ConfigDict, Field, field_validator

from .db import normalize_utc_iso


class StrictModel(BaseModel):
    """Reject unknown fields (such as document_name, filename, spool_hash) on API boundaries."""

    model_config = ConfigDict(extra="forbid", str_strip_whitespace=True)


class AuthorizeRequest(StrictModel):
    station_id: str = Field(..., min_length=1, max_length=128)
    card_uid: str = Field(..., min_length=1, max_length=128)
    period_id: str | None = Field(default=None, min_length=1, max_length=64)


class AuthorizeResponse(BaseModel):
    allowed: bool
    reason: str
    student_id: str | None = None
    card_uid: str
    period_id: str | None = None
    confirmed_balance: int = 0
    overage_units: int = 0
    negative_balance_permitted: bool = True
    roster_version: int = 0


class RosterEntryOut(BaseModel):
    student_id: str
    card_uid: str
    status: Literal["ACTIVE", "INACTIVE"]


class RosterSnapshotResponse(BaseModel):
    roster_version: int
    updated_at: str
    unchanged: bool = False
    entries: list[RosterEntryOut]


class UsageEventIn(StrictModel):
    event_uid: str = Field(..., min_length=1, max_length=128)
    station_id: str = Field(..., min_length=1, max_length=128)
    session_id: str = Field(..., min_length=1, max_length=128)
    student_id: str = Field(..., min_length=1, max_length=64)
    card_uid: str = Field(..., min_length=1, max_length=128)
    auth_mode: Literal["ONLINE", "OFFLINE_CACHE"]
    printer_queue: str = Field(..., min_length=1, max_length=256)
    windows_job_id: int = Field(..., ge=0)
    count_source: str = Field(..., min_length=1, max_length=128)
    raw_total_pages: int | None = Field(default=None, ge=0)
    raw_pages_printed: int | None = Field(default=None, ge=0)
    raw_dm_copies: int | None = Field(default=None, ge=0)
    raw_event307_pages: int | None = Field(default=None, ge=0)
    raw_duplex: str | None = Field(default=None, max_length=64)
    raw_color_mode: str | None = Field(default=None, max_length=64)
    raw_job_status: str = Field(..., min_length=1, max_length=128)
    job_accepted_at: datetime
    job_observed_at: datetime

    @field_validator("job_accepted_at", "job_observed_at")
    @classmethod
    def require_tz(cls, v: datetime) -> datetime:
        if v.tzinfo is None:
            raise ValueError("Timestamp must include explicit timezone or 'Z'")
        return v

    def normalized_accepted_utc(self) -> str:
        return normalize_utc_iso(self.job_accepted_at)

    def normalized_observed_utc(self) -> str:
        return normalize_utc_iso(self.job_observed_at)


class UsageEventAck(BaseModel):
    event_uid: str
    outcome: Literal["accepted_unverified", "duplicate_ignored", "conflicting_duplicate"]
    verification_status: Literal[
        "PENDING_VERIFICATION",
        "VERIFIED_POSTED",
        "EXCEPTION_REVIEW",
        "REJECTED",
    ]
    confirmed_charge_created: bool = False
    detail: str


class HeartbeatIn(StrictModel):
    station_id: str = Field(..., min_length=1, max_length=128)
    gatekeeper_state: Literal["LOCKED", "UNLOCKED", "DRAINING"]
    pending_outbox_count: int = Field(..., ge=0)
    observed_at: datetime

    @field_validator("observed_at")
    @classmethod
    def require_tz(cls, v: datetime) -> datetime:
        if v.tzinfo is None:
            raise ValueError("Timestamp must include explicit timezone or 'Z'")
        return v


class HeartbeatAck(BaseModel):
    station_id: str
    recorded_at: str
    roster_version: int
