import json
import uuid

import pytest

from app.config import Settings
from app.providers.queue import RedisListQueue, build_queue, make_job
from app.providers.storage import build_storage


class FakeRedis:
    def __init__(self):
        self.lists: dict[str, list[str]] = {}

    def lpush(self, key, value):
        self.lists.setdefault(key, []).insert(0, value)


def test_make_job_shape():
    rid = uuid.uuid4()
    job = make_job(rid)
    assert job["receipt_id"] == str(rid)
    assert job["type"] == "receipt.pdf"
    assert job["attempt"] == 1
    uuid.UUID(job["job_id"])


def test_local_queue_pushes_json():
    r = FakeRedis()
    q = RedisListQueue(r, "jobs")
    q.publish({"a": 1})
    assert json.loads(r.lists["jobs"][0]) == {"a": 1}


def test_build_queue_local_requires_redis():
    with pytest.raises(ValueError):
        build_queue(Settings(cloud_provider="local"))


def test_build_queue_validates_cloud_config():
    with pytest.raises(ValueError, match="PUBSUB_TOPIC"):
        build_queue(Settings(cloud_provider="gcp"))
    with pytest.raises(ValueError, match="AZURE_SERVICEBUS_NAMESPACE"):
        build_queue(Settings(cloud_provider="azure"))


def test_build_storage_validates_config():
    with pytest.raises(ValueError, match="S3_ENDPOINT_URL"):
        build_storage(Settings(cloud_provider="local", s3_endpoint_url=None))
    with pytest.raises(ValueError, match="AZURE_STORAGE_ACCOUNT_URL"):
        build_storage(Settings(cloud_provider="azure"))


def test_settings_from_env(monkeypatch):
    monkeypatch.setenv("CLOUD_PROVIDER", "aws")
    monkeypatch.setenv("CORS_ORIGINS", "http://a, http://b")
    s = Settings()
    assert s.cloud_provider == "aws"
    assert s.cors_origin_list == ["http://a", "http://b"]
    monkeypatch.setenv("CLOUD_PROVIDER", "oracle")
    with pytest.raises(ValueError):
        Settings()
