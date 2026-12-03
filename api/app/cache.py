"""Read-through cache on Valkey/Redis.

The cache is an optimisation only: if Valkey is unavailable, every call falls
back to the database and a warning is logged. Invalidation uses a version
counter, so a write bumps the version and all older keys simply expire.
"""

import json
import logging
from typing import Any, Protocol

import redis

from .metrics import CACHE_EVENTS

log = logging.getLogger(__name__)


class Cache(Protocol):
    def get_json(self, key: str) -> Any | None: ...
    def set_json(self, key: str, value: Any) -> None: ...
    def version(self, namespace: str) -> int: ...
    def bump(self, namespace: str) -> None: ...
    def close(self) -> None: ...


class RedisCache:
    def __init__(self, client: redis.Redis, ttl_seconds: int, prefix: str = "ledgerlite:cache:") -> None:
        self.client = client
        self.ttl = ttl_seconds
        self.prefix = prefix

    def get_json(self, key: str) -> Any | None:
        try:
            raw = self.client.get(self.prefix + key)
        except redis.RedisError as exc:
            CACHE_EVENTS.labels("error").inc()
            log.warning("cache get failed", extra={"error": str(exc)})
            return None
        if raw is None:
            CACHE_EVENTS.labels("miss").inc()
            return None
        CACHE_EVENTS.labels("hit").inc()
        return json.loads(raw)

    def set_json(self, key: str, value: Any) -> None:
        try:
            self.client.set(self.prefix + key, json.dumps(value, default=str), ex=self.ttl)
        except redis.RedisError as exc:
            CACHE_EVENTS.labels("error").inc()
            log.warning("cache set failed", extra={"error": str(exc)})

    def version(self, namespace: str) -> int:
        try:
            return int(self.client.get(f"{self.prefix}{namespace}:version") or 0)
        except redis.RedisError:
            return -1  # unknown version: callers skip the cache

    def bump(self, namespace: str) -> None:
        try:
            self.client.incr(f"{self.prefix}{namespace}:version")
        except redis.RedisError as exc:
            log.warning("cache invalidation failed", extra={"error": str(exc)})

    def close(self) -> None:
        self.client.close()


class NullCache:
    """Used in tests and when caching is disabled."""

    def get_json(self, key: str) -> Any | None:
        return None

    def set_json(self, key: str, value: Any) -> None:
        return None

    def version(self, namespace: str) -> int:
        return 0

    def bump(self, namespace: str) -> None:
        return None

    def close(self) -> None:
        return None
