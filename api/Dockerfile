# syntax=docker/dockerfile:1
# LedgerLite API (FastAPI). Build context: ./api

# ---- build: install pinned dependencies into a virtualenv ----
FROM python:3.14.11-alpine3.24@sha256:b2b27d69687bdc7f560d17c3dd9b588d944aea91d665389bd8ca80d2dd11d6fa AS build
ENV PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
WORKDIR /build
RUN python -m venv /opt/venv
COPY requirements.txt .
RUN /opt/venv/bin/pip install -r requirements.txt \
 && find /opt/venv -type d \( -name tests -o -name test \) -prune -exec rm -rf {} + \
 && find /opt/venv -type d -name __pycache__ -prune -exec rm -rf {} + \
 && /opt/venv/bin/pip uninstall --yes pip

# ---- runtime: only the venv and the app code ----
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
COPY app ./app
USER 10001:10001
EXPOSE 8000
HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD ["python", "-c", "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8000/healthz', timeout=2).status == 200 else 1)"]
# One uvicorn process per container; scale with replicas. SIGTERM is handled by uvicorn.
CMD ["uvicorn", "app.main:app", "--host", "0.0.0.0", "--port", "8000", "--timeout-graceful-shutdown", "25"]
