import json
from datetime import UTC, date, datetime
from decimal import Decimal

import pytest
from sqlalchemy import create_engine, select

import report
from storage import build_storage


class MemStorage:
    def __init__(self):
        self.objects = {}

    def put(self, key, data, content_type):
        self.objects[key] = (data, content_type)


@pytest.fixture
def engine():
    eng = create_engine("sqlite://")
    report.metadata.create_all(eng)
    ts = lambda d, h: datetime(2026, 12, d, h, tzinfo=UTC)  # noqa: E731
    with eng.begin() as c:
        c.execute(report.invoices.insert(), [
            {"id": "i1", "amount": Decimal("100.00"), "currency": "INR", "created_at": ts(1, 10)},
            {"id": "i2", "amount": Decimal("50.25"), "currency": "INR", "created_at": ts(1, 23)},
            {"id": "i3", "amount": Decimal("9.99"), "currency": "USD", "created_at": ts(1, 5)},
            {"id": "i4", "amount": Decimal("1.00"), "currency": "INR", "created_at": ts(2, 0)},  # next day
        ])
        c.execute(report.receipts.insert(), [
            {"id": "r1", "size_bytes": 1000, "pdf_status": "done", "attempts": 1, "created_at": ts(1, 11), "processed_at": ts(1, 11)},
            {"id": "r2", "size_bytes": 500, "pdf_status": "failed", "attempts": 3, "created_at": ts(1, 12), "processed_at": ts(1, 13)},
            {"id": "r3", "size_bytes": 200, "pdf_status": "pending", "attempts": 0, "created_at": ts(2, 1), "processed_at": None},
        ])
    return eng


def test_summary_counts_one_utc_day(engine):
    with engine.connect() as c:
        s = report.build_summary(c, date(2026, 12, 1))
    assert s["invoices"]["created"] == 3
    assert s["invoices"]["amount_by_currency"] == {"INR": "150.25", "USD": "9.99"}
    assert s["receipts"] == {"uploaded": 2, "uploaded_bytes": 1500}
    assert s["pdfs"] == {"generated": 1, "failed": 1}
    assert s["backlog_now"] == 1


def test_run_writes_object_and_is_idempotent(engine):
    store = MemStorage()
    day = date(2026, 12, 1)
    report.run(engine, store, day, "reports/usage")
    report.run(engine, store, day, "reports/usage")  # re-run: upsert, no duplicate key error

    data, ctype = store.objects["reports/usage/2026-12-01.json"]
    assert ctype == "application/json"
    assert json.loads(data)["invoices"]["created"] == 3
    with engine.connect() as c:
        rows = c.execute(select(report.usage_reports)).all()
    assert len(rows) == 1
    assert rows[0].object_key == "reports/usage/2026-12-01.json"


def test_resolve_report_date():
    assert report.resolve_report_date("2026-11-30") == date(2026, 11, 30)
    assert report.resolve_report_date(None, datetime(2026, 12, 3, 0, 30, tzinfo=UTC)) == date(2026, 12, 2)


def test_normalise_db_url():
    assert report.normalise_db_url("postgres://u:p@h/d") == "postgresql+psycopg://u:p@h/d"
    assert report.normalise_db_url("postgresql+psycopg://u:p@h/d") == "postgresql+psycopg://u:p@h/d"


def test_storage_config_validation():
    with pytest.raises(ValueError, match="S3_ENDPOINT_URL"):
        build_storage({"CLOUD_PROVIDER": "local"})
    with pytest.raises(ValueError, match="unsupported"):
        build_storage({"CLOUD_PROVIDER": "oracle"})
