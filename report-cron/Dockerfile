# syntax=docker/dockerfile:1
# LedgerLite nightly usage report. Run-to-completion CronJob. Build context: ./report-cron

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
COPY report.py storage.py ./
USER 10001:10001
# Exit code: 0 ok, 1 failed, 143 SIGTERM. Re-runs are safe.
CMD ["python", "report.py"]
