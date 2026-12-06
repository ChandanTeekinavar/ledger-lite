# syntax=docker/dockerfile:1
# LedgerLite database migrations (Alembic). Run-to-completion Job. Build context: ./migrations

FROM python:3.14.10-alpine3.24 AS build
ENV PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
RUN python -m venv /opt/venv
COPY requirements.txt .
RUN /opt/venv/bin/pip install -r requirements.txt \
 && find /opt/venv -type d \( -name tests -o -name test \) -prune -exec rm -rf {} + \
 && find /opt/venv -type d -name __pycache__ -prune -exec rm -rf {} +

FROM python:3.14.10-alpine3.24
ENV PATH="/opt/venv/bin:$PATH" \
    PYTHONUNBUFFERED=1 \
    PYTHONDONTWRITEBYTECODE=1
RUN adduser -S -D -H -u 10001 -s /sbin/nologin app
WORKDIR /app
COPY --from=build /opt/venv /opt/venv
COPY alembic.ini env.py json_log.py script.py.mako ./
COPY versions ./versions
USER 10001:10001
# DATABASE_URL (needs DDL rights) is required. Exit code 0 = success.
CMD ["alembic", "upgrade", "head"]
