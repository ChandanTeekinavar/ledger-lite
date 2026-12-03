"""LedgerLite nightly usage report.

Summarises one UTC day (default: yesterday), writes the JSON report to object storage
at  <REPORT_PREFIX>/<YYYY-MM-DD>.json  and upserts a row into `usage_reports`.
Safe to re-run for the same day. Exit code 0 on success, 1 on failure, 143 on SIGTERM.

    python report.py                # yesterday (UTC)
    REPORT_DATE=2026-12-01 python report.py
"""

from __future__ import annotations

import json
import logging
import os
import signal
import sys
from datetime import UTC, date, datetime, time, timedelta
from decimal import Decimal

from sqlalchemy import (
    JSON,
    BigInteger,
    Column,
    Date,
    DateTime,
    Integer,
    MetaData,
    Numeric,
    String,
    Table,
    create_engine,
    func,
    select,
)
from sqlalchemy.dialects import postgresql, sqlite
from sqlalchemy.engine import Connection, Engine

from storage import build_storage

log = logging.getLogger("ledgerlite.report")

# Minimal table definitions (the schema is owned by migrations/).
metadata = MetaData()
invoices = Table(
    "invoices", metadata,
    Column("id", String), Column("amount", Numeric(12, 2)), Column("currency", String(3)),
    Column("created_at", DateTime(timezone=True)),
)
receipts = Table(
    "receipts", metadata,
    Column("id", String), Column("size_bytes", BigInteger), Column("pdf_status", String(16)),
    Column("attempts", Integer), Column("created_at", DateTime(timezone=True)),
    Column("processed_at", DateTime(timezone=True)),
)
usage_reports = Table(
    "usage_reports", metadata,
    Column("report_date", Date, primary_key=True),
    Column("summary", postgresql.JSONB().with_variant(JSON(), "sqlite")),
    Column("object_key", String(512)),
    Column("created_at", DateTime(timezone=True)),
    Column("updated_at", DateTime(timezone=True)),
)


class JsonFormatter(logging.Formatter):
    _skip = set(logging.LogRecord("", 0, "", 0, "", None, None).__dict__) | {"message", "taskName"}

    def format(self, record: logging.LogRecord) -> str:
        payload = {
            "ts": datetime.fromtimestamp(record.created, UTC).isoformat(timespec="milliseconds"),
            "level": record.levelname.lower(),
            "service": "report-cron",
            "logger": record.name,
            "msg": record.getMessage(),
        }
        payload.update({k: v for k, v in record.__dict__.items() if k not in self._skip and not k.startswith("_")})
        if record.exc_info:
            payload["exc"] = self.formatException(record.exc_info)
        return json.dumps(payload, default=str)


def configure_logging(level: str) -> None:
    handler = logging.StreamHandler(sys.stdout)
    handler.setFormatter(JsonFormatter())
    logging.basicConfig(level=level.upper(), handlers=[handler], force=True)
    for noisy in ("botocore", "boto3", "urllib3", "azure", "google"):
        logging.getLogger(noisy).setLevel(logging.WARNING)


def normalise_db_url(url: str) -> str:
    for prefix in ("postgres://", "postgresql://"):
        if url.startswith(prefix):
            return "postgresql+psycopg://" + url[len(prefix):]
    return url


def resolve_report_date(value: str | None, now: datetime | None = None) -> date:
    if value:
        return date.fromisoformat(value)
    now = now or datetime.now(UTC)
    return (now - timedelta(days=1)).date()


def build_summary(conn: Connection, day: date) -> dict:
    start = datetime.combine(day, time.min, tzinfo=UTC)
    end = start + timedelta(days=1)

    inv_rows = conn.execute(
        select(invoices.c.currency, func.count(), func.coalesce(func.sum(invoices.c.amount), 0))
        .where(invoices.c.created_at >= start, invoices.c.created_at < end)
        .group_by(invoices.c.currency)
        .order_by(invoices.c.currency)
    ).all()

    uploaded, upload_bytes = conn.execute(
        select(func.count(), func.coalesce(func.sum(receipts.c.size_bytes), 0))
        .where(receipts.c.created_at >= start, receipts.c.created_at < end)
    ).one()

    processed = dict(
        conn.execute(
            select(receipts.c.pdf_status, func.count())
            .where(receipts.c.processed_at >= start, receipts.c.processed_at < end)
            .group_by(receipts.c.pdf_status)
        ).all()
    )

    backlog = conn.execute(
        select(func.count()).where(receipts.c.pdf_status.in_(("pending", "processing")))
    ).scalar_one()

    return {
        "report_date": day.isoformat(),
        "window_utc": {"start": start.isoformat(), "end": end.isoformat()},
        "invoices": {
            "created": sum(int(n) for _, n, _ in inv_rows),
            "amount_by_currency": {cur: str(Decimal(total).quantize(Decimal("0.01"))) for cur, _, total in inv_rows},
        },
        "receipts": {"uploaded": int(uploaded), "uploaded_bytes": int(upload_bytes)},
        "pdfs": {"generated": int(processed.get("done", 0)), "failed": int(processed.get("failed", 0))},
        "backlog_now": int(backlog),
        "generated_at": datetime.now(UTC).isoformat(),
    }


def save_report(conn: Connection, day: date, summary: dict, object_key: str) -> None:
    now = datetime.now(UTC)
    values = {"report_date": day, "summary": summary, "object_key": object_key, "created_at": now, "updated_at": now}
    insert = (postgresql.insert if conn.dialect.name == "postgresql" else sqlite.insert)(usage_reports)
    stmt = insert.values(**values).on_conflict_do_update(
        index_elements=[usage_reports.c.report_date],
        set_={"summary": summary, "object_key": object_key, "updated_at": now},
    )
    conn.execute(stmt)


def run(engine: Engine, storage, day: date, prefix: str) -> dict:
    object_key = f"{prefix.rstrip('/')}/{day.isoformat()}.json"
    with engine.begin() as conn:
        summary = build_summary(conn, day)
        storage.put(object_key, json.dumps(summary, indent=2).encode(), "application/json")
        save_report(conn, day, summary, object_key)
    return {"object_key": object_key, **summary}


def _on_sigterm(signum, frame):  # noqa: ARG001
    raise SystemExit(143)


def main() -> int:
    configure_logging(os.environ.get("LOG_LEVEL", "INFO"))
    signal.signal(signal.SIGTERM, _on_sigterm)
    try:
        day = resolve_report_date(os.environ.get("REPORT_DATE"))
        database_url = os.environ.get("DATABASE_URL")
        if not database_url:
            raise ValueError("DATABASE_URL is not set")
        engine = create_engine(normalise_db_url(database_url), pool_pre_ping=True)
        storage = build_storage(os.environ)
        log.info("report started", extra={"report_date": day.isoformat()})
        result = run(engine, storage, day, os.environ.get("REPORT_PREFIX", "reports/usage"))
        log.info("report finished", extra={"object_key": result["object_key"], "invoices_created": result["invoices"]["created"],
                                           "receipts_uploaded": result["receipts"]["uploaded"], "pdfs": result["pdfs"]})
        return 0
    except SystemExit:
        log.warning("report interrupted by SIGTERM")
        raise
    except Exception:
        log.exception("report failed")
        return 1


if __name__ == "__main__":
    sys.exit(main())
