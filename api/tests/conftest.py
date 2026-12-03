"""Unit-test fixtures: SQLite in memory plus in-memory fakes for storage, queue and cache.

No Postgres, Valkey, MinIO or cloud account is needed to run `pytest`.
"""

import pytest
from fastapi.testclient import TestClient
from sqlalchemy import create_engine
from sqlalchemy.pool import StaticPool

from app.cache import NullCache
from app.config import Settings
from app.db import Database
from app.main import create_app
from app.models import Base


class FakeStorage:
    def __init__(self) -> None:
        self.objects: dict[str, tuple[bytes, str]] = {}

    def put(self, key: str, data: bytes, content_type: str) -> None:
        self.objects[key] = (data, content_type)

    def get(self, key: str) -> bytes:
        return self.objects[key][0]

    def check(self) -> None:
        pass


class FakeQueue:
    def __init__(self) -> None:
        self.jobs: list[dict] = []
        self.fail = False

    def publish(self, job: dict) -> None:
        if self.fail:
            raise RuntimeError("queue down")
        self.jobs.append(job)

    def close(self) -> None:
        pass


class DictCache(NullCache):
    def __init__(self) -> None:
        self.data: dict = {}
        self.versions: dict[str, int] = {}

    def get_json(self, key):
        return self.data.get(key)

    def set_json(self, key, value):
        self.data[key] = value

    def version(self, namespace):
        return self.versions.get(namespace, 0)

    def bump(self, namespace):
        self.versions[namespace] = self.versions.get(namespace, 0) + 1


@pytest.fixture
def settings() -> Settings:
    return Settings(database_url="sqlite://", cloud_provider="local", max_upload_mb=1, log_level="WARNING")


@pytest.fixture
def db():
    engine = create_engine(
        "sqlite://", connect_args={"check_same_thread": False}, poolclass=StaticPool
    )
    Base.metadata.create_all(engine)
    return Database(engine)


@pytest.fixture
def storage() -> FakeStorage:
    return FakeStorage()


@pytest.fixture
def queue() -> FakeQueue:
    return FakeQueue()


@pytest.fixture
def cache() -> DictCache:
    return DictCache()


@pytest.fixture
def client(settings, db, storage, queue, cache):
    app = create_app(settings, db=db, cache=cache, storage=storage, queue=queue)
    with TestClient(app) as c:
        yield c
