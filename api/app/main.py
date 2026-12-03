"""FastAPI application factory.

Run with:  uvicorn app.main:app --host 0.0.0.0 --port 8000
SIGTERM is handled by uvicorn: it stops accepting connections, finishes
in-flight requests (bounded by --timeout-graceful-shutdown) and then runs the
lifespan shutdown below, which closes DB, cache and queue clients.
"""

import logging
import time
import uuid
from contextlib import asynccontextmanager

import redis
from fastapi import FastAPI, Request
from fastapi.middleware.cors import CORSMiddleware

from .cache import Cache, NullCache, RedisCache
from .config import Settings, get_settings
from .db import Database, build_engine
from .logging_setup import configure_logging, request_id_var
from .metrics import HTTP_LATENCY, HTTP_REQUESTS
from .providers.queue import JobQueue, build_queue
from .providers.storage import ObjectStorage, build_storage
from .routes import api, ops

log = logging.getLogger("ledgerlite.api")

_UNLOGGED_PATHS = {"/healthz", "/readyz", "/metrics"}


def create_app(
    settings: Settings | None = None,
    *,
    db: Database | None = None,
    cache: Cache | None = None,
    storage: ObjectStorage | None = None,
    queue: JobQueue | None = None,
) -> FastAPI:
    settings = settings or get_settings()
    configure_logging(settings.log_level, "api")

    @asynccontextmanager
    async def lifespan(app: FastAPI):
        redis_client = None
        if cache is None or (queue is None and settings.cloud_provider == "local"):
            redis_client = redis.Redis.from_url(
                settings.redis_url, socket_timeout=2, socket_connect_timeout=2, health_check_interval=30
            )
        app.state.settings = settings
        app.state.db = db or Database(build_engine(settings))
        app.state.cache = cache or (RedisCache(redis_client, settings.cache_ttl_seconds) if redis_client else NullCache())
        app.state.storage = storage or build_storage(settings)
        app.state.queue = queue or build_queue(settings, redis_client)
        log.info("api started", extra={"cloud_provider": settings.cloud_provider, "env": settings.app_env})
        try:
            yield
        finally:
            log.info("api shutting down")
            app.state.queue.close()
            app.state.cache.close()
            app.state.db.dispose()
            if redis_client is not None:
                redis_client.close()
            log.info("api stopped")

    app = FastAPI(title="LedgerLite API", version="1.0.0", lifespan=lifespan)

    if settings.cors_origin_list:
        app.add_middleware(
            CORSMiddleware,
            allow_origins=settings.cors_origin_list,
            allow_methods=["GET", "POST"],
            allow_headers=["*"],
        )

    @app.middleware("http")
    async def observe(request: Request, call_next):
        rid = request.headers.get("x-request-id") or uuid.uuid4().hex
        token = request_id_var.set(rid)
        start = time.perf_counter()
        status_code = 500
        try:
            response = await call_next(request)
            status_code = response.status_code
            response.headers["x-request-id"] = rid
            return response
        finally:
            elapsed = time.perf_counter() - start
            route = request.scope.get("route")
            route_path = getattr(route, "path", "unmatched")
            HTTP_REQUESTS.labels(request.method, route_path, str(status_code)).inc()
            HTTP_LATENCY.labels(request.method, route_path).observe(elapsed)
            if request.url.path not in _UNLOGGED_PATHS:
                log.info(
                    "request",
                    extra={"method": request.method, "path": request.url.path, "status": status_code,
                           "duration_ms": round(elapsed * 1000, 1)},
                )
            request_id_var.reset(token)

    app.include_router(ops)
    app.include_router(api)
    return app


app = create_app()
