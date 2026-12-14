# syntax=docker/dockerfile:1
# LedgerLite database migrations (Alembic). Run-to-completion Job. Build context: ./migrations

FROM python:3.14.11-alpine3.24@sha256:b2b27d69687bdc7f560d17c3dd9b588d944aea91d665389bd8ca80d2dd11d6fa AS build
ENV PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
WORKDIR /build
RUN python -m venv /opt/venv
COPY requirements.txt .
RUN /opt/venv/bin/pip install -r requirements.txt \
 && find /opt/venv -type d \( -name tests -o -name test \) -prune -exec rm -rf {} + \
 && find /opt/venv -type d -name __pycache__ -prune -exec rm -rf {} + \
 && /opt/venv/bin/pip uninstall --yes pip

FROM python:3.14.11-alpine3.24@sha256:b2b27d69687bdc7f560d17c3dd9b588d944aea91d665389bd8ca80d2dd11d6fa
# Security fixes published after the base image was built. The app needs no package manager at run time.
RUN apk upgrade --no-cache \
 && /usr/local/bin/python -m pip uninstall --yes pip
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
