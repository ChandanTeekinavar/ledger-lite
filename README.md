# LedgerLite

LedgerLite is a small expense and invoice SaaS. Users create invoices, upload receipt
images or PDFs, and a background worker turns each receipt into a one-page PDF summary.
A nightly job writes a usage report.

This repository is the **application source only**. There are no Dockerfiles, compose files,
Helm charts, Kubernetes manifests or CI/CD pipelines here; packaging and deployment are owned
by the platform/DevOps team.

| Component | Tech | Path | What it does |
|---|---|---|---|
| web | React 19 + Vite 8 (static build) | [`web/`](web) | UI: list and create invoices, upload receipts, see PDF status, download PDFs |
| api | Python 3.12+ / FastAPI | [`api/`](api) | REST API. PostgreSQL via SQLAlchemy, Valkey/Redis cache, uploads to object storage, publishes jobs |
| worker | .NET 8 | [`worker/`](worker) | Consumes jobs, renders the PDF summary (PDFsharp), saves it to object storage, updates the DB |
| migrations | Python / Alembic | [`migrations/`](migrations) | Database schema. Runs as a separate step **before** a new api version starts |
| report-cron | Python | [`report-cron/`](report-cron) | Nightly usage report to object storage and the `usage_reports` table |

Every component is configured **only through environment variables** and supports
`CLOUD_PROVIDER = local | aws | gcp | azure`:

| `CLOUD_PROVIDER` | Object storage | Job queue | Runs without a cloud account |
|---|---|---|---|
| `local` | MinIO (S3 API) | Valkey/Redis list | yes |
| `aws` | S3 | SQS (+ DLQ) | no |
| `gcp` | Cloud Storage | Pub/Sub (+ dead-letter topic) | no |
| `azure` | Blob Storage | Service Bus queue (+ built-in DLQ) | no |

All cloud SDKs use their **default credential chain**: no access keys are read or passed in
code. That makes them work with EKS Pod Identity / IRSA, GKE Workload Identity and AKS
Workload Identity.

---

## Contents

1. [Architecture](#1-architecture)
2. [Prerequisites](#2-prerequisites)
3. [Start the dependencies (Docker)](#3-start-the-dependencies-docker)
4. [Run the components natively](#4-run-the-components-natively)
5. [Verify it works](#5-verify-it-works)
6. [Unit tests](#6-unit-tests)
7. [Environment variable reference](#7-environment-variable-reference)
8. [Notes for the DevOps engineer](#8-notes-for-the-devops-engineer)
9. [Stop and clean up](#9-stop-and-clean-up)
10. [Known limitations](#10-known-limitations)

---

## 1. Architecture

```mermaid
flowchart LR
    U[Browser] -->|static files| WEB[web<br/>React static build]
    U -->|/api/* JSON + multipart| API[api<br/>FastAPI :8000]
    API -->|SQL| PG[(PostgreSQL)]
    API -->|cache get/set| VK[(Valkey / Redis)]
    API -->|put receipt / get PDF| OBJ[(Object storage<br/>MinIO / S3 / GCS / Blob)]
    API -->|publish job| Q[[Queue<br/>Valkey list / SQS / PubSub / Service Bus]]
    Q -->|receive| WK[worker<br/>.NET 8 :8081]
    WK -->|get receipt, put PDF| OBJ
    WK -->|update status| PG
    Q -. after MAX_ATTEMPTS .-> DLQ[[Dead-letter queue]]
    MIG[migrations<br/>Alembic] -->|DDL, before api rollout| PG
    CRON[report-cron<br/>nightly] -->|read usage| PG
    CRON -->|put report JSON| OBJ
```

### How the components talk to each other

1. **Create an invoice**: `web → POST /api/invoices → api → PostgreSQL`. The api bumps a cache
   version in Valkey so cached invoice lists are invalidated.
2. **Upload a receipt**: `web → POST /api/invoices/{id}/receipts` (multipart, max 10 MB, PNG/JPEG/PDF).
   The api:
   1. stores the file at `receipts/<invoice_id>/<receipt_id>/<filename>`;
   2. inserts a `receipts` row with `pdf_status = pending`;
   3. publishes a job `{"job_id", "type": "receipt.pdf", "receipt_id", "attempt": 1}`;
   4. answers `202 Accepted`.
3. **Worker**: receives the job and checks the receipt row. It then:
   1. sets the status to `processing`;
   2. downloads the original and renders the PDF summary (with an image preview for PNG/JPEG);
   3. writes `pdfs/<invoice_id>/<receipt_id>.pdf`;
   4. sets `pdf_status = done` and acknowledges the message.
4. **Failures**: transient errors are retried with exponential backoff (5 s, 10 s, …). After
   `MAX_ATTEMPTS` (default 3) deliveries, the job is dead-lettered and the receipt is marked
   `failed` with `last_error`. Permanent errors (unparseable message, receipt row missing) are
   dead-lettered at once. Duplicate deliveries of an already `done` receipt are acknowledged and
   skipped (idempotent).
5. **Status and download**: the web UI polls `GET /api/invoices/{id}` every 2 s while a receipt is
   `pending` or `processing`, then shows a link to `GET /api/receipts/{id}/pdf`. The api streams
   the PDF from object storage, so the bucket stays private (no presigned URLs).
6. **Nightly report**: `report-cron` summarises one UTC day and writes `reports/usage/<date>.json`
   to object storage and a row in `usage_reports`. It is safe to re-run.

The browser always calls the API at the **same origin under `/api`**. In development the Vite dev
server proxies `/api` to the api. In a cluster, route `/` to web and `/api` to api on one hostname.
No CORS is needed, and one web build works in every environment.

### Repository layout

```
api/            FastAPI app (app/), tests/, requirements*.txt, .env.example
migrations/     alembic.ini, env.py, versions/, requirements.txt, .env.example
worker/         LedgerLite.Worker.sln, src/LedgerLite.Worker, tests/LedgerLite.Worker.Tests, global.json
report-cron/    report.py, storage.py, tests/, requirements*.txt, .env.example
web/            Vite + React app (src/), package.json + package-lock.json, .env.example
scripts/        smoke-test.sh (end to end), dlq-test.sh (retry + dead-letter, local mode)
```

---

## 2. Prerequisites

| Tool | Version | Used for |
|---|---|---|
| Python | **3.12 or newer** (tested with 3.14.10) | api, migrations, report-cron |
| .NET SDK | **8.0** (tested with 8.0.133), including the **ASP.NET Core 8.0 runtime** | worker |
| Node.js / npm | **22 LTS or newer** (tested with Node 26.13.1, npm 12.2.3) | web |
| Docker | any recent (tested with 29.10.1) | running Postgres, Valkey and MinIO locally |
| curl, bash, python3 | any | verification scripts |
| A TrueType sans font | DejaVu, Liberation or Noto | worker PDF rendering (present on most desktops) |

Installation hints:

- Arch: `sudo pacman -S python dotnet-sdk-8.0 aspnet-runtime-8.0 aspnet-targeting-pack-8.0 nodejs npm`
- Debian/Ubuntu: `sudo apt install python3 python3-venv dotnet-sdk-8.0 nodejs npm fonts-dejavu-core`
- macOS: `brew install python@3.13 node` and `brew install --cask dotnet-sdk@8`

Dependency versions are pinned exactly: `requirements*.txt` (`==`), `web/package-lock.json`
(plus exact versions in `package.json`), and exact `PackageReference` versions plus
`worker/global.json`.

---

## 3. Start the dependencies (Docker)

Only the backing services run in containers; the application components run natively.

> **Why `127.0.0.1` and not `localhost`?** The ports are published on IPv4 loopback only, and on
> some Linux setups `localhost` resolves to IPv6 `::1` first. All examples and `.env.example`
> files use `127.0.0.1` to avoid "connection refused".

```bash
# PostgreSQL 17
docker run -d --name ledgerlite-postgres \
  -e POSTGRES_USER=ledgerlite -e POSTGRES_PASSWORD=ledgerlite -e POSTGRES_DB=ledgerlite \
  -p 127.0.0.1:5432:5432 -v ledgerlite-pgdata:/var/lib/postgresql/data \
  postgres:17.9

# Valkey 8 (cache, and the job queue in local mode)
docker run -d --name ledgerlite-valkey \
  -p 127.0.0.1:6379:6379 -v ledgerlite-valkey:/data \
  valkey/valkey:8.1.12 valkey-server --appendonly yes

# MinIO (S3-compatible object storage). API on :9000, web console on :9001
docker run -d --name ledgerlite-minio \
  -e MINIO_ROOT_USER=minioadmin -e MINIO_ROOT_PASSWORD=minioadmin \
  -p 127.0.0.1:9000:9000 -p 127.0.0.1:9001:9001 -v ledgerlite-minio:/data \
  cgr.dev/chainguard/minio@sha256:0e37bf3b452dbea1f62d0782961a91304e051460f3b87cfd6bc65a5acdd66560 \
  server /data --console-address :9001

# Wait until they are ready
until docker exec ledgerlite-postgres pg_isready -U ledgerlite -d ledgerlite >/dev/null 2>&1; do sleep 1; done
until curl -sf http://127.0.0.1:9000/minio/health/ready >/dev/null; do sleep 1; done
docker exec ledgerlite-valkey valkey-cli ping     # PONG

# Create the bucket
docker run --rm --network host \
  -e MC_HOST_local=http://minioadmin:minioadmin@127.0.0.1:9000 \
  cgr.dev/chainguard/minio-client@sha256:d2817986e3aae7ba8d7e2bbbd39f190a08efa787183dedac8b027aa4e614a453 \
  mb --ignore-existing local/ledgerlite-receipts
```

MinIO console: http://127.0.0.1:9001 (user `minioadmin`, password `minioadmin`).

> **About the MinIO image.** MinIO no longer publishes the `minio/minio` and `minio/mc` images on
> Docker Hub; they now return "repository does not exist". Chainguard's free MinIO images
> (MinIO `RELEASE.2026-11-23T00-10-37Z` at the digest above) are used instead. The free tier
> only offers `:latest`, so they are pinned by digest. The app only uses the generic S3 API, so
> any S3-compatible store works (set `S3_ENDPOINT_URL`).

---

## 4. Run the components natively

Each component has a `.env.example`. Copy it to `.env` and load it into your shell with
`set -a; source .env; set +a`. The code never reads `.env` files itself; in a cluster the same
variables come from ConfigMaps and Secrets.

Use one terminal per long-running component.

### 4.1 Migrations (always first)

```bash
cd migrations
python3 -m venv .venv
.venv/bin/pip install -r requirements.txt
cp .env.example .env && set -a && source .env && set +a
.venv/bin/alembic upgrade head        # creates invoices, receipts, usage_reports
.venv/bin/alembic current             # -> 0001 (head)
```

`alembic upgrade head --sql` prints the SQL without touching the database.

### 4.2 API (port 8000)

```bash
cd api
python3 -m venv .venv
.venv/bin/pip install -r requirements-dev.txt     # requirements.txt alone for production
cp .env.example .env && set -a && source .env && set +a
.venv/bin/uvicorn app.main:app --host 0.0.0.0 --port 8000 --timeout-graceful-shutdown 20
```

OpenAPI docs: http://127.0.0.1:8000/docs

### 4.3 Worker (port 8081)

```bash
cd worker
cp .env.example .env && set -a && source .env && set +a
dotnet run --project src/LedgerLite.Worker
# release build: dotnet publish src/LedgerLite.Worker -c Release -o out && dotnet out/LedgerLite.Worker.dll
```

The startup log line `Worker starting: ... font=/usr/share/fonts/...` shows which font file was found.

### 4.4 Web (port 5173)

```bash
cd web
npm ci
npm run dev           # http://127.0.0.1:5173, proxies /api to API_PROXY_TARGET (default http://127.0.0.1:8000)
npm run build         # static files in web/dist
```

### 4.5 Report job (run once)

```bash
cd report-cron
python3 -m venv .venv
.venv/bin/pip install -r requirements-dev.txt
cp .env.example .env && set -a && source .env && set +a
.venv/bin/python report.py                         # yesterday (UTC)
REPORT_DATE=$(date -u +%F) .venv/bin/python report.py  # today, handy right after testing
```

---

## 5. Verify it works

With the dependencies, api, worker and web running:

**1. Health checks**

```bash
curl -i http://127.0.0.1:8000/healthz     # 200 {"status":"ok"}             (liveness)
curl -i http://127.0.0.1:8000/readyz      # 200 {"status":"ok","database":"up"} (readiness)
curl -s http://127.0.0.1:8000/metrics | grep ledgerlite_
curl -i http://127.0.0.1:8081/healthz     # 200 {"status":"ok","heartbeat_age_seconds":...}
curl -s http://127.0.0.1:8081/metrics | grep ledgerlite_worker
```

**2. Create an invoice**

```bash
INVOICE_ID=$(curl -s -X POST http://127.0.0.1:8000/api/invoices \
  -H 'Content-Type: application/json' \
  -d '{"customer_name":"Acme Traders","amount":"1499.50","currency":"INR"}' \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
echo "$INVOICE_ID"
curl -s http://127.0.0.1:8000/api/invoices | python3 -m json.tool
```

**3. Upload a receipt** (any PNG, JPEG or PDF up to 10 MB)

```bash
RECEIPT_ID=$(curl -s -X POST "http://127.0.0.1:8000/api/invoices/$INVOICE_ID/receipts" \
  -F "file=@/path/to/receipt.png;type=image/png" \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
echo "$RECEIPT_ID"
```

**4. Confirm the worker generated the PDF**

```bash
curl -s "http://127.0.0.1:8000/api/receipts/$RECEIPT_ID" | python3 -m json.tool
# "pdf_status": "done", "pdf_url": "/api/receipts/<id>/pdf"  (usually within 1-2 seconds)

curl -s -o summary.pdf "http://127.0.0.1:8000/api/receipts/$RECEIPT_ID/pdf"
head -c 5 summary.pdf; echo          # %PDF-

# The object is also in MinIO:
docker run --rm --network host -e MC_HOST_local=http://minioadmin:minioadmin@127.0.0.1:9000 \
  cgr.dev/chainguard/minio-client@sha256:d2817986e3aae7ba8d7e2bbbd39f190a08efa787183dedac8b027aa4e614a453 \
  ls --recursive local/ledgerlite-receipts/pdfs/
```

You can also do all of this in the browser at http://127.0.0.1:5173.

**5. Scripted end-to-end smoke test**

```bash
scripts/smoke-test.sh
```

It checks api and worker health, readiness and metrics, the web app and its `/api` proxy. It then
creates an invoice, uploads a generated PNG, waits for `done`, downloads the PDF and checks its
`%PDF-` header, and cross-checks the list and the worker's `done` counter. It exits non-zero on
the first failure.

To run it against a deployed environment, override the URLs and set the ones you can't reach to
empty to skip those checks:

```bash
API_URL=https://app.example.com WEB_URL=https://app.example.com WORKER_URL= scripts/smoke-test.sh
```

**6. Retry and dead-letter test (local mode)**

```bash
scripts/dlq-test.sh
```

It queues a job whose receipt file does not exist. The script checks that the worker retries it,
moves it to `ledgerlite-jobs:dlq` after 3 attempts, and marks the receipt `failed`. It then
checks that a poison message is dead-lettered at once. It takes about 20 s.

**7. Nightly report**

```bash
cd report-cron && set -a && source .env && set +a
REPORT_DATE=$(date -u +%F) .venv/bin/python report.py
docker exec ledgerlite-postgres psql -U ledgerlite -d ledgerlite -c 'select report_date, summary from usage_reports'
```

---

## 6. Unit tests

None of the unit tests needs Postgres, Valkey, MinIO or a cloud account.

```bash
(cd api         && .venv/bin/python -m pytest)   # 20 tests: endpoints (SQLite + fakes), cache, validation, providers
(cd report-cron && .venv/bin/python -m pytest)   # 5 tests: daily summary, idempotent upsert, config
(cd worker      && dotnet test)                  # 27 tests: retry policy, processor outcomes, PDF, config parsing
(cd web         && npm test)                     # 6 tests: list, create, upload, status polling, errors
```

The worker PDF tests need a TrueType font on the machine (see Prerequisites).

---

## 7. Environment variable reference

### api

| Variable | Default | Description |
|---|---|---|
| `CLOUD_PROVIDER` | `local` | `local`, `aws`, `gcp` or `azure` |
| `DATABASE_URL` | `postgresql+psycopg://ledgerlite:ledgerlite@127.0.0.1:5432/ledgerlite` | **Secret.** SQLAlchemy URL (psycopg 3 driver) |
| `DB_POOL_SIZE` / `DB_MAX_OVERFLOW` | `5` / `5` | Connection pool per process. Max connections = replicas × (pool + overflow) |
| `REDIS_URL` | `redis://127.0.0.1:6379/0` | Valkey/Redis: cache, plus the queue in `local` mode. `rediss://` for TLS, `redis://:password@host` for auth |
| `CACHE_TTL_SECONDS` | `60` | TTL of cached invoice reads |
| `STORAGE_BUCKET` | `ledgerlite-receipts` | Bucket (S3/GCS/MinIO) or container (Azure) |
| `S3_ENDPOINT_URL` | – | `local` only: MinIO/S3-compatible endpoint, e.g. `http://127.0.0.1:9000` |
| `AWS_REGION` | – | `aws` (and `local`, any value) |
| `AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY` | – | `local` only: MinIO credentials, read by boto3's default chain. **Never set in the clouds** |
| `QUEUE_NAME` | `ledgerlite-jobs` | Local list name, SQS queue name or Service Bus queue name |
| `SQS_QUEUE_URL` | – | `aws`, optional: skips the `GetQueueUrl` call |
| `GCP_PROJECT_ID` | – | `gcp`: project of the Pub/Sub topic and the bucket |
| `PUBSUB_TOPIC` | – | `gcp`: topic to publish jobs to |
| `AZURE_STORAGE_ACCOUNT_URL` | – | `azure`: `https://<account>.blob.core.windows.net` |
| `AZURE_SERVICEBUS_NAMESPACE` | – | `azure`: `<namespace>.servicebus.windows.net` (FQDN, no connection string) |
| `MAX_UPLOAD_MB` | `10` | Upload size limit (413 above it) |
| `ALLOWED_CONTENT_TYPES` | `image/png,image/jpeg,application/pdf` | Accepted upload types (415 otherwise) |
| `CORS_ORIGINS` | empty | Comma-separated origins. Empty disables CORS (same-origin `/api` setup) |
| `LOG_LEVEL` | `INFO` | `DEBUG`, `INFO`, `WARNING`, `ERROR` |
| `APP_ENV` | `development` | Free-form label, included in the startup log |

Port and bind address are uvicorn arguments: `--host 0.0.0.0 --port 8000`.

### worker

| Variable | Default | Description |
|---|---|---|
| `CLOUD_PROVIDER` | `local` | `local`, `aws`, `gcp` or `azure` |
| `DATABASE_URL` | `postgresql://ledgerlite:ledgerlite@127.0.0.1:5432/ledgerlite` | **Secret.** Same URL format as the Python components (`+psycopg` is accepted and ignored); `?sslmode=require` is supported. A native Npgsql string (`Host=...;`) also works |
| `REDIS_URL` | `redis://127.0.0.1:6379/0` | `local` only (queue) |
| `STORAGE_BUCKET` | `ledgerlite-receipts` | Bucket or container |
| `S3_ENDPOINT_URL`, `AWS_REGION`, `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` | – | As for the api (keys are for local MinIO only) |
| `QUEUE_NAME` | `ledgerlite-jobs` | Local list, SQS queue or Service Bus queue |
| `SQS_QUEUE_URL` | – | `aws`, optional |
| `SQS_DLQ_URL` | – | `aws`, optional: the worker sends dead-lettered jobs here explicitly. Without it the message is released and the queue's redrive policy moves it |
| `GCP_PROJECT_ID` | – | `gcp`, required |
| `PUBSUB_SUBSCRIPTION` | – | `gcp`, required: pull subscription name |
| `PUBSUB_DEAD_LETTER_TOPIC` | – | `gcp`, optional: publish dead-lettered jobs explicitly; otherwise the subscription's dead-letter policy does it |
| `AZURE_STORAGE_ACCOUNT_URL`, `AZURE_SERVICEBUS_NAMESPACE` | – | `azure`, required |
| `MAX_ATTEMPTS` | `3` | Deliveries before dead-lettering. Keep equal to the queue's max-delivery setting |
| `RETRY_BASE_DELAY_SECONDS` | `5` | Backoff = base × 2^(attempt−1), capped at 5 min |
| `WORKER_CONCURRENCY` | `1` | Parallel jobs per process |
| `WORKER_PORT` | `8081` | Port for `/healthz` and `/metrics` |
| `SHUTDOWN_TIMEOUT_SECONDS` | `30` | How long SIGTERM waits for the in-flight job |
| `HEALTH_STALE_SECONDS` | `120` | `/healthz` returns 503 when the consumer loop has not ticked for this long |
| `PDF_FONT_DIR` | system font dirs | Directory searched for `DejaVuSans.ttf` / `LiberationSans-Regular.ttf` / `NotoSans-Regular.ttf` |
| `WORKER_ID` | hostname | `local` only: names this worker's in-flight list |
| `LOG_LEVEL` | `Information` | `Debug`, `Information`, `Warning`, `Error` |

### migrations

| Variable | Default | Description |
|---|---|---|
| `DATABASE_URL` | – (required) | **Secret.** Needs DDL rights. `postgres://`, `postgresql://` and `postgresql+psycopg://` are accepted |

### report-cron

| Variable | Default | Description |
|---|---|---|
| `CLOUD_PROVIDER` | `local` | `local`, `aws`, `gcp` or `azure` |
| `DATABASE_URL` | – (required) | **Secret.** Read access to `invoices` and `receipts`; write access to `usage_reports` |
| `STORAGE_BUCKET` | `ledgerlite-receipts` | Where the report JSON is written |
| `REPORT_PREFIX` | `reports/usage` | Object key prefix |
| `REPORT_DATE` | yesterday (UTC) | `YYYY-MM-DD`, to backfill a specific day |
| `S3_ENDPOINT_URL`, `AWS_REGION`, `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` | – | As for the api (`local` / `aws`) |
| `GCP_PROJECT_ID` | – | `gcp` |
| `AZURE_STORAGE_ACCOUNT_URL` | – | `azure` |
| `LOG_LEVEL` | `INFO` | |

### web

| Variable | When | Description |
|---|---|---|
| `API_PROXY_TARGET` | `npm run dev` / `npm run preview` | Where the dev server proxies `/api` (default `http://127.0.0.1:8000`) |
| `VITE_API_BASE_URL` | `npm run build` (baked in) | Leave **empty** for the recommended same-origin `/api` setup. Only set it if the API is on another origin; then also set `CORS_ORIGINS` on the api |

---

## 8. Notes for the DevOps engineer

### Ports and probes

| Component | Port | Liveness | Readiness | Metrics |
|---|---|---|---|---|
| api | 8000 (uvicorn `--port`) | `GET /healthz` (process only, no dependency checks) | `GET /readyz` (`SELECT 1` on Postgres; 503 when down) | `GET /metrics` |
| worker | 8081 (`WORKER_PORT`) | `GET /healthz` (503 if the consumer loop is stuck > `HEALTH_STALE_SECONDS`) | use `/healthz`; the worker serves no traffic | `GET /metrics` |
| web | static files | `GET /` | `GET /` | – |
| migrations | – | run-to-completion Job; exit 0 = success | | |
| report-cron | – | run-to-completion (CronJob); exit 0 ok, 1 failed, 143 SIGTERM | | |

- **Readiness checks only the database.** Valkey is a cache: if it is down, the api serves from
  Postgres and logs warnings. In `local` mode, uploads fail with 503 because Valkey is also the queue.
- **Graceful shutdown on SIGTERM.**
  - api: uvicorn stops accepting new connections, finishes in-flight requests (bounded by
    `--timeout-graceful-shutdown`), then closes the DB pool, cache and queue clients.
  - worker: stops receiving at once and lets the in-flight job finish within
    `SHUTDOWN_TIMEOUT_SECONDS` (default 30).
  - Set `terminationGracePeriodSeconds` above these values (for example 45), and add a short
    `preStop` sleep on the api so endpoints are removed before shutdown starts.
- **One uvicorn process per container.** Scale with replicas, not `--workers`: Prometheus metrics
  are per process.
- **Upload size.** The api accepts 10 MB, but most proxies default lower (ingress-nginx defaults to
  1 MB). Raise the request body limit on the ingress, Gateway or load balancer to at least 11 MB.

### Metrics (Prometheus text format)

- api:
  - `ledgerlite_http_requests_total{method,route,status}`
  - `ledgerlite_http_request_duration_seconds` (histogram)
  - `ledgerlite_invoices_created_total`
  - `ledgerlite_receipts_uploaded_total`
  - `ledgerlite_receipt_upload_bytes_total`
  - `ledgerlite_jobs_published_total{result}`
  - `ledgerlite_cache_events_total{result=hit|miss|error}`
  - Python process metrics
- worker:
  - `ledgerlite_worker_jobs_total{result=done|retry|dead_letter|skipped}` (all series pre-created at 0)
  - `ledgerlite_worker_job_duration_seconds`
  - `ledgerlite_worker_jobs_in_flight`
  - `ledgerlite_worker_receive_errors_total`
  - `ledgerlite_worker_pdf_bytes_total`
  - .NET runtime and Npgsql pool metrics
- Useful alerts:
  - `increase(ledgerlite_worker_jobs_total{result="dead_letter"}[15m]) > 0`
  - DLQ depth from the cloud provider's metrics
  - api 5xx ratio
  - `/readyz` failures

### Logs

All components write one JSON object per line to stdout, with no log files.
- **api:** `ts`, `level`, `service`, `msg`, `request_id`, plus fields such as `invoice_id`,
  `receipt_id`, `job_id`, `duration_ms`. Each request gets an `x-request-id` (taken from the
  incoming header or generated) and it is echoed in the response.
- **worker:** standard .NET JSON console format (`Timestamp`, `LogLevel`, `Category`, `Message`,
  `Scopes`). The scope carries `job_id`, `receipt_id` and `delivery`.
- **migrations and report-cron:** `ts`, `level`, `service`, `msg`.

### Deployment order and migrations

1. Run `alembic upgrade head` as a Job (Helm pre-install/pre-upgrade hook or a pipeline step)
   **before** rolling out a new api or worker version. Write each migration so the version
   currently running keeps working (expand first, contract in a later release).
2. Concurrent runs are safe: `env.py` takes a Postgres advisory lock, so two Jobs starting together
   run one after the other.
3. The api and worker never create or alter tables.

### Cloud permissions per component

Identity comes from the platform. **Do not create access keys.** Give each component its own
identity (service account / role) with only the permissions below.

| Component | AWS (IAM role via Pod Identity / IRSA) | GCP (Workload Identity service account) | Azure (Workload Identity, RBAC) |
|---|---|---|---|
| api | `s3:PutObject` on `receipts/*`; `s3:GetObject` on `pdfs/*`; `sqs:SendMessage` (+ `sqs:GetQueueUrl` unless `SQS_QUEUE_URL` is set) | `roles/storage.objectCreator` + `roles/storage.objectViewer` on the bucket; `roles/pubsub.publisher` on the topic | `Storage Blob Data Contributor` on the container; `Azure Service Bus Data Sender` on the queue |
| worker | `s3:GetObject` on `receipts/*`; `s3:PutObject` on `pdfs/*`; `sqs:ReceiveMessage`, `sqs:DeleteMessage`, `sqs:ChangeMessageVisibility`, `sqs:GetQueueUrl`; `sqs:SendMessage` on the DLQ if `SQS_DLQ_URL` is set | `roles/storage.objectUser` on the bucket (overwrite on retry needs delete); `roles/pubsub.subscriber` on the subscription; `roles/pubsub.publisher` on the dead-letter topic if `PUBSUB_DEAD_LETTER_TOPIC` is set | `Storage Blob Data Contributor`; `Azure Service Bus Data Receiver` on the queue |
| report-cron | `s3:PutObject` on `reports/*` | `roles/storage.objectUser` (re-runs overwrite) | `Storage Blob Data Contributor` |
| migrations | none (database only) | none | none |
| web | none | none | none |

If the bucket uses a customer-managed KMS key, also grant the matching encrypt and decrypt
permissions (`kms:GenerateDataKey`/`kms:Decrypt`, `roles/cloudkms.cryptoKeyEncrypterDecrypter`,
or Key Vault crypto user).

### Queue and dead-letter configuration per cloud

The worker's `MAX_ATTEMPTS` and the queue's own max-delivery setting should be the same value:

| Cloud | Required queue setup |
|---|---|
| AWS | SQS queue plus a DLQ, with a redrive policy `maxReceiveCount = 3`. Visibility timeout ≥ 60 s. Optionally pass the DLQ URL as `SQS_DLQ_URL` |
| GCP | Topic, plus a **pull** subscription with a dead-letter policy and an ack deadline ≥ 60 s. Pub/Sub's minimum `max_delivery_attempts` is 5, so set **`MAX_ATTEMPTS=5`** on GCP to match, or set `PUBSUB_DEAD_LETTER_TOPIC` so the worker dead-letters explicitly after its own count. **Without a dead-letter policy, Pub/Sub does not report delivery attempts**, so the worker can't count retries. The Pub/Sub service agent needs publisher on the dead-letter topic and subscriber on the subscription |
| Azure | Service Bus queue with `MaxDeliveryCount = 3`, lock duration ≥ 60 s. Dead-lettered messages go to `<queue>/$DeadLetterQueue`. Abandoned messages are redelivered immediately (no backoff delay) |
| local | Nothing to configure. Keys: `ledgerlite-jobs`, `ledgerlite-jobs:delayed` (retry schedule), `ledgerlite-jobs:processing:<WORKER_ID>`, `ledgerlite-jobs:dlq` |

### Secrets

| Secret | Used by | Notes |
|---|---|---|
| `DATABASE_URL` (contains the DB password) | api, worker, migrations, report-cron | Ideally two roles: a DDL/owner role for migrations, and a DML-only app role for api, worker and report-cron. Use `?sslmode=require` with managed databases |
| `REDIS_URL` password | api, worker (local mode) | Only if Valkey auth or TLS is enabled |
| MinIO keys (`AWS_ACCESS_KEY_ID` / `AWS_SECRET_ACCESS_KEY`) | api, worker, report-cron | **Local / in-cluster MinIO only.** Never set in AWS, GCP or Azure; identity comes from the platform |

There are no cloud credentials, API keys or connection strings in the code. Service Bus uses the
namespace FQDN with `DefaultAzureCredential`. The web build has no secrets: anything prefixed
`VITE_` is public.

### Object storage layout

```
receipts/<invoice_id>/<receipt_id>/<filename>   originals (written by api)
pdfs/<invoice_id>/<receipt_id>.pdf              summaries (written by worker)
reports/usage/<YYYY-MM-DD>.json                 nightly reports (written by report-cron)
```

Keep the bucket private (the api streams PDFs). Lifecycle rules can target these prefixes, for
example moving `receipts/` to a cheaper class after 90 days.

### Building images: things the code needs

- **worker** needs the ASP.NET Core runtime, so use the `mcr.microsoft.com/dotnet/aspnet:8.0`
  base, not `runtime:8.0`. It also needs a TrueType font in the image (`fonts-dejavu-core` on
  Debian/Ubuntu, `font-dejavu` on Alpine) or `PDF_FONT_DIR` pointing to one. Without a font the
  worker fails at startup with a clear error. The project uses `InvariantGlobalization`, so no ICU
  is needed.
- **api** and **report-cron** use `psycopg[binary]`, which ships wheels for glibc and musl, so no
  libpq build step is needed.
- **web** builds to static files in `web/dist`. Any static server works. Route `/api` to the api
  on the same host, and fall back to `index.html` (the app uses hash routes, so no rewrites are
  strictly required).
- **report-cron** schedule: for example `15 0 * * *` UTC. Use `concurrencyPolicy: Forbid`.
  Re-runs are safe.

---

## 9. Stop and clean up

Stop api, worker and web with Ctrl+C (they shut down gracefully), then:

```bash
docker rm -f ledgerlite-postgres ledgerlite-valkey ledgerlite-minio
docker volume rm ledgerlite-pgdata ledgerlite-valkey ledgerlite-minio    # deletes all local data
```

---

## 10. Known limitations

- **No authentication or tenancy yet.** All invoices are visible to every caller. Put the app
  behind an authenticating proxy, or keep it private, until auth is added.
- **The local queue is for development only.** In-flight jobs of a crashed worker are recovered
  only when a worker with the same `WORKER_ID` restarts. Use the cloud queues in real environments.
- **Azure retries have no backoff.** Service Bus redelivers abandoned messages immediately.
- **Reports are UTC days.**
- **Dependency versions** (December 2026):
  - PDFsharp is pinned to **6.2.4**, the last MIT-licensed release. 6.5.0 and later are AGPL-3.0
    with a runtime licence check.
  - Npgsql is pinned to **10.0.4**, because 11.x targets .NET 10 only.
  - AWSSDK 4.1.x depends on System.IO.Hashing 11, which prints a framework-support warning on
    net8. AWS lists net8 as supported, so the worker project sets `SuppressTfmSupportBuildWarnings`.
