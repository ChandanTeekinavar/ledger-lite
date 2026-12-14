# LedgerLite

LedgerLite is a small expense and invoice SaaS. Users create invoices, upload receipt
images or PDFs, and a background worker turns each receipt into a one-page PDF summary.
A nightly job writes a usage report.

This repository contains the **application source**, a multi-stage Dockerfile per component, a
`docker-compose.yml`, a published **Helm chart** ([section 5](#5-run-it-on-kubernetes-helm)) and plain
[Kubernetes manifests](ledger-lite-releases/kubernetes-manifests) for a local k3s cluster.
There are no CI/CD pipelines yet.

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
3. [Run it locally (step by step)](#3-run-it-locally-step-by-step)
4. [Run it with Docker](#4-run-it-with-docker)
5. [Run it on Kubernetes (Helm)](#5-run-it-on-kubernetes-helm)
6. [Unit tests](#6-unit-tests)
7. [Environment variable reference](#7-environment-variable-reference)
8. [Notes for the DevOps engineer](#8-notes-for-the-devops-engineer)
9. [Known limitations](#9-known-limitations)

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
*/Dockerfile    one multi-stage Dockerfile (+ .dockerignore) per component; web/docker/ holds the nginx template
docker-compose.yml   the whole stack in containers (see section 4)
ledger-lite-releases/kubernetes-manifests/   Kustomize manifests for local k3s (see its README)
ledger-lite-releases/helm-chart/             Helm chart (see its README and PUBLISHING.md)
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

## 3. Run it locally (step by step)

Follow this section from top to bottom and the whole application runs on your machine: the
backing services (PostgreSQL, Valkey, MinIO) in Docker, and the application components
natively. No cloud account is needed (`CLOUD_PROVIDER=local`).

You need the tools from [Prerequisites](#2-prerequisites) and **four terminals**. Open **every
terminal in the repository root**, the folder that contains this `README.md`. The commands
work in bash and zsh.

| Terminal | What runs there | Ports |
|---|---|---|
| 1 | Checks, one-time setup, Docker dependencies, migrations, and later the verification commands | 5432, 6379, 9000, 9001 |
| 2 | api | 8000 |
| 3 | worker | 8081 |
| 4 | web | 5173 |

> **Why `127.0.0.1` and not `localhost`?** The containers publish their ports on the IPv4
> loopback only. On some Linux machines `localhost` resolves to the IPv6 address `::1` first,
> which gives "connection refused" even though the service is running. Every command and
> `.env.example` here uses `127.0.0.1` to avoid that.

### 3.1 Check the prerequisites (terminal 1)

```bash
python3 --version          # Python 3.12 or newer
dotnet --list-sdks         # a line starting with 8.0.
dotnet --list-runtimes     # must include Microsoft.AspNetCore.App 8.0.x
node --version             # v22 or newer
docker info --format '{{.ServerVersion}}'   # prints a version, so Docker is running
```

If one of them is missing, install it (see the installation hints in section 2) before you go on.

### 3.2 One-time setup (terminal 1)

Do this once after cloning. It creates the `.env` files from the examples and installs every
component's dependencies (about 2–3 minutes).

```bash
# 1. Environment files. The local defaults in .env.example work as they are.
for d in api worker migrations report-cron; do
  [ -f "$d/.env" ] || cp "$d/.env.example" "$d/.env"
done

# 2. Python virtual environments for api, migrations and report-cron
for d in api migrations report-cron; do
  python3 -m venv "$d/.venv"
  "$d/.venv/bin/pip" install -q -U pip
done
api/.venv/bin/pip install -q -r api/requirements-dev.txt
migrations/.venv/bin/pip install -q -r migrations/requirements.txt
report-cron/.venv/bin/pip install -q -r report-cron/requirements-dev.txt

# 3. Web dependencies (exact versions from package-lock.json)
(cd web && npm ci)

# 4. Build the worker once, so its first start is quick
dotnet build worker/src/LedgerLite.Worker
```

The last command should end with `Build succeeded.`

### 3.3 Start PostgreSQL, Valkey and MinIO (terminal 1)

```bash
# PostgreSQL 17: the database
docker run -d --name ledgerlite-postgres \
  -e POSTGRES_USER=ledgerlite -e POSTGRES_PASSWORD=ledgerlite -e POSTGRES_DB=ledgerlite \
  -p 127.0.0.1:5432:5432 -v ledgerlite-pgdata:/var/lib/postgresql/data \
  postgres:17.12-alpine3.25

# Valkey 8: the cache, and the job queue in local mode
docker run -d --name ledgerlite-valkey \
  -p 127.0.0.1:6379:6379 -v ledgerlite-valkey:/data \
  valkey/valkey:8.1.12 valkey-server --appendonly yes

# MinIO: S3-compatible object storage (API on :9000, web console on :9001)
docker run -d --name ledgerlite-minio \
  -e MINIO_ROOT_USER=minioadmin -e MINIO_ROOT_PASSWORD=minioadmin \
  -p 127.0.0.1:9000:9000 -p 127.0.0.1:9001:9001 -v ledgerlite-minio:/data \
  cgr.dev/chainguard/minio@sha256:0e37bf3b452dbea1f62d0782961a91304e051460f3b87cfd6bc65a5acdd66560 \
  server /data --console-address :9001
```

Wait until all three are ready, then create the storage bucket:

```bash
until docker exec ledgerlite-postgres pg_isready -h 127.0.0.1 -U ledgerlite -d ledgerlite >/dev/null 2>&1; do sleep 1; done   # TCP check: passes only after first-run init
until curl -sf http://127.0.0.1:9000/minio/health/ready >/dev/null; do sleep 1; done
docker exec ledgerlite-valkey valkey-cli ping          # expect: PONG

docker run --rm --network host \
  -e MC_HOST_local=http://minioadmin:minioadmin@127.0.0.1:9000 \
  cgr.dev/chainguard/minio-client@sha256:d2817986e3aae7ba8d7e2bbbd39f190a08efa787183dedac8b027aa4e614a453 \
  mb --ignore-existing local/ledgerlite-receipts      # expect: Bucket created successfully
```

`docker ps` should now list `ledgerlite-postgres`, `ledgerlite-valkey` and `ledgerlite-minio`.

> **About the MinIO image.** MinIO no longer publishes `minio/minio` and `minio/mc` on Docker
> Hub. Chainguard's free MinIO images are used instead, pinned by digest because the free tier
> only offers `:latest`. The app uses the plain S3 API, so any S3-compatible store works.

### 3.4 Run the database migrations (terminal 1)

Migrations always run **before** the api starts.

```bash
cd migrations
set -a; source .env; set +a
.venv/bin/alembic upgrade head      # creates invoices, receipts, usage_reports
.venv/bin/alembic current           # expect: 0001 (head)
cd ..
```

### 3.5 Start the api (terminal 2)

```bash
cd api
set -a; source .env; set +a
.venv/bin/uvicorn app.main:app --host 0.0.0.0 --port 8000
```

It is ready when the log shows `"msg": "api started"`. Leave it running.

### 3.6 Start the worker (terminal 3)

```bash
cd worker
set -a; source .env; set +a
dotnet run --project src/LedgerLite.Worker
```

It is ready when the log shows `Worker starting: provider=local port=8081 font=...`. Leave it
running.

### 3.7 Start the web UI (terminal 4)

```bash
cd web
npm run dev
```

It is ready when Vite prints `Local: http://localhost:5173/`. Leave it running. (Open it as
`http://127.0.0.1:5173`; the dev server forwards `/api` to the api on port 8000.)

### 3.8 Use the application

Open **http://127.0.0.1:5173** in your browser.

1. Fill in **New invoice** (for example customer `Acme Traders`, amount `1499.50`, currency
   `INR`) and click **Create invoice**. The invoice appears in the list.
2. Click the invoice number to open it.
3. Under **Upload receipt**, choose any PNG, JPEG or PDF up to 10 MB and click **Upload**.
4. The receipt's badge goes from `pending` to `done` within 1–2 seconds; the page refreshes by
   itself. Click **Download PDF** to get the summary.

Other places to look while it runs:

| What | Where |
|---|---|
| api and worker logs (one JSON object per line) | terminals 2 and 3 |
| Interactive API docs | http://127.0.0.1:8000/docs |
| MinIO console (user `minioadmin`, password `minioadmin`) | http://127.0.0.1:9001, bucket `ledgerlite-receipts`, folders `receipts/` and `pdfs/` |
| Prometheus metrics | http://127.0.0.1:8000/metrics and http://127.0.0.1:8081/metrics |

### 3.9 Verify with curl (terminal 1)

The same flow without the browser, run from the repository root:

```bash
# Health, readiness and metrics
curl -s http://127.0.0.1:8000/healthz; echo     # {"status":"ok"}
curl -s http://127.0.0.1:8000/readyz; echo      # {"status":"ok","database":"up"}
curl -s http://127.0.0.1:8081/healthz; echo     # {"status":"ok","heartbeat_age_seconds":...}

# Create an invoice
INVOICE_ID=$(curl -s -X POST http://127.0.0.1:8000/api/invoices \
  -H 'Content-Type: application/json' \
  -d '{"customer_name":"Acme Traders","amount":"1499.50","currency":"INR"}' \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
echo "invoice: $INVOICE_ID"

# Make a small sample receipt image (sample-receipt.png)
python3 -c '
import struct, zlib
w, h = 200, 120
raw = b"".join(b"\x00" + b"".join(bytes((x % 256, (y * 2) % 256, 160)) for x in range(w)) for y in range(h))
chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
open("sample-receipt.png", "wb").write(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))
'

# Upload it
RECEIPT_ID=$(curl -s -X POST "http://127.0.0.1:8000/api/invoices/$INVOICE_ID/receipts" \
  -F "file=@sample-receipt.png;type=image/png" \
  | python3 -c 'import json,sys; print(json.load(sys.stdin)["id"])')
echo "receipt: $RECEIPT_ID"

# Wait a moment, then check that the worker generated the PDF
sleep 3
curl -s "http://127.0.0.1:8000/api/receipts/$RECEIPT_ID" | python3 -m json.tool   # "pdf_status": "done"

# Download the PDF and check that it really is a PDF
curl -s -o receipt-summary.pdf "http://127.0.0.1:8000/api/receipts/$RECEIPT_ID/pdf"
head -c 5 receipt-summary.pdf; echo      # %PDF-

# Clean up the two local files
rm -f sample-receipt.png receipt-summary.pdf
```

### 3.10 Run the automated checks (terminal 1)

```bash
scripts/smoke-test.sh     # end-to-end check, about 5 seconds; ends with SMOKE TEST PASSED
scripts/dlq-test.sh       # retry and dead-letter check, about 20 seconds; ends with DLQ TEST PASSED
```

`smoke-test.sh` checks api and worker health, readiness and metrics, the web app and its `/api`
proxy. It creates an invoice, uploads a generated PNG, waits for the PDF, downloads it and checks
it. `dlq-test.sh` queues a job whose receipt file does not exist, checks that the worker retries
it and moves it to `ledgerlite-jobs:dlq` after 3 attempts, and checks that a malformed message
goes there at once.

To run the smoke test against a deployed environment, override the URLs and set the ones you
can't reach to empty:

```bash
API_URL=https://app.example.com WEB_URL=https://app.example.com WORKER_URL= scripts/smoke-test.sh
```

### 3.11 Run the nightly report by hand (terminal 1)

```bash
cd report-cron
set -a; source .env; set +a
REPORT_DATE=$(date -u +%F) .venv/bin/python report.py    # today's report; without REPORT_DATE it reports yesterday (UTC)
cd ..
docker exec ledgerlite-postgres psql -U ledgerlite -d ledgerlite -c 'select report_date, object_key from usage_reports'
```

The report JSON is also in MinIO under `reports/usage/`.

### 3.12 Stop everything

1. Press **Ctrl+C** in terminals 2, 3 and 4. The api and worker shut down gracefully.
2. In terminal 1, remove the containers:

   ```bash
   docker rm -f ledgerlite-postgres ledgerlite-valkey ledgerlite-minio
   ```

3. Optional: also delete the data. Skip this if you want your invoices to be there next time.

   ```bash
   docker volume rm ledgerlite-pgdata ledgerlite-valkey ledgerlite-minio
   ```

### 3.13 Starting again later

Skip 3.1 and 3.2. Run 3.3 (start the containers and create the bucket), then 3.4 to 3.7. If you
kept the volumes, your data is still there; running the bucket creation and the migrations again
is harmless.

### 3.14 If something fails

| Symptom | Cause and fix |
|---|---|
| `Conflict. The container name "/ledgerlite-..." is already in use` | The container is left over from an earlier run. Remove it with the command in 3.12, step 2, then run 3.3 again |
| `bind: address already in use` on 5432, 6379, 9000 or 9001 | Another service (for example a local PostgreSQL) uses the port. Stop it, or find it with `ss -ltnp 'sport = :5432'` |
| `address already in use` on 8000, 8081 or 5173 | An earlier api, worker or web is still running. Stop it with Ctrl+C in its terminal, or find the PID with `ss -ltnp 'sport = :8000'` |
| `connection refused` to 5432, 6379 or 9000 | A container is not running (`docker ps`), or a URL was changed to `localhost` (see the note at the top of this section) |
| `relation "invoices" does not exist` | The migrations did not run. Do 3.4 |
| `bad interpreter: ... .venv/bin/python3: no such file or directory` | The repository folder was moved or renamed after the virtual environments were created (they store absolute paths). Delete them with `rm -rf api/.venv migrations/.venv report-cron/.venv` and repeat step 2 of 3.2 |
| `.venv/bin/...: No such file or directory` | The one-time setup (3.2) was skipped |
| Worker: `No usable TTF font found` | Install a font package (`fonts-dejavu-core` on Debian/Ubuntu, `ttf-dejavu` on Arch) or set `PDF_FONT_DIR` in `worker/.env` |
| Worker: `You must install or update .NET to run this application` / missing `Microsoft.AspNetCore.App` | Install the ASP.NET Core 8.0 runtime (see section 2) |
| Upload returns `503` | Valkey is down; in local mode it is also the job queue. Check `docker ps` |
| A receipt stays `pending` | The worker is not running. Check terminal 3 |
| A receipt shows `failed` | See `last_error` in `GET /api/receipts/<id>` and the worker log in terminal 3 |

---

## 4. Run it with Docker

Every component has a multi-stage `Dockerfile`, and `docker-compose.yml` starts the whole stack
(PostgreSQL, Valkey, MinIO, migrations, api, worker, web) with `CLOUD_PROVIDER=local`. No cloud
account is needed, and you do **not** need Python, .NET or Node installed, only Docker.

### 4.1 The images

| Image | Build context | Base (build, then runtime) | Size | Runs as | Port |
|---|---|---|---|---|---|
| `ledgerlite/api` | `api/` | `python:3.14.11-alpine3.24` | 202 MB | UID 10001 | 8000 |
| `ledgerlite/worker` | `worker/` | `dotnet/sdk:8.0.428-alpine3.24`, then `dotnet/aspnet:8.0.34-alpine3.24` + `font-dejavu` | 150 MB | UID 1654 | 8081 |
| `ledgerlite/web` | `web/` | `node:26.14.0-alpine3.25`, then `nginx-unprivileged:1.31.7-alpine3.24-slim` | 28 MB | UID 101 | 8080 |
| `ledgerlite/migrations` | `migrations/` | `python:3.14.11-alpine3.24` | 88 MB | UID 10001 | none (Job) |
| `ledgerlite/report-cron` | `report-cron/` | `python:3.14.11-alpine3.24` | 141 MB | UID 10001 | none (CronJob) |

Sizes are `docker images` output for `linux/amd64`, version 0.2.0.

**Checks for 0.2.0** (Trivy 0.77.0, hadolint 2.14.0, kubeconform 0.7.0):

| Check | Result |
|---|---|
| `trivy image` on the five images | 0 vulnerabilities |
| `hadolint` on the five Dockerfiles | No findings |
| `helm lint --strict` | Passes (info: no icon) |
| `helm template` with every `ci/` values file, then `kubeconform -strict` | All valid |
| Bundled `postgres` image | 26 upstream findings in its `gosu` binary, 1 of them critical; fixed only by a new upstream image |
| Bundled `valkey` image | 3 high (busybox), fixed only by a new upstream image |
| Bundled MinIO images | 0 high or critical |
| `trivy config` on the rendered chart and Dockerfiles | 1 high, a false positive (the SQL setup script names `PASSWORD`) |

Raw output: [docs/part1-evidence.md](docs/part1-evidence.md).

- **Multi-stage:** compilers, SDKs, the pip cache and `node_modules` stay in the build stage; the final
  images contain only the runtime and the built output. Tests are not copied in.
- **Versions** are exact tags pinned by digest. Alpine security updates are applied at build time and
  `pip` is removed from the Python images. Kept on purpose: **.NET 8**
  (the worker targets `net8.0`, see `worker/global.json`). Python packages come from
  the exact pins in `requirements.txt`.
- **No secrets are baked in.** Everything is configured by environment variables at run time
  (section 7). All containers run as a non-root user.
- **Health checks** are built in (`HEALTHCHECK`): api `/healthz`, worker `/healthz`, web `/`.
- **web** is nginx serving the static build, and it proxies `/api` to `API_UPSTREAM`
  (default `http://api:8000`) with a body limit of 11 MB, mirroring the ingress setup. Behind an
  ingress or Gateway that already routes `/api` you can ignore the proxy. With a read-only root
  filesystem, mount a writable volume (for example an `emptyDir`) at `/etc/nginx/conf.d`, because the
  config is rendered from a template at start-up.
- **worker** needs the ASP.NET Core runtime image and a TTF font, both included.

### 4.2 Start the whole stack

From the repository root:

```bash
docker compose up -d --build
docker compose ps -a
```

The first build takes a few minutes. When it is done you should see `postgres`, `valkey`, `api`,
`worker` and `web` as `Up ... (healthy)`, and `migrate` and `minio-init` as `Exited (0)`; that is
correct, they are one-shot steps (the bucket is created and the migrations run **before** the api and
worker start, because they are declared as dependencies).

| What | Where |
|---|---|
| Web UI | http://127.0.0.1:8080 |
| API (and docs) | http://127.0.0.1:8000, http://127.0.0.1:8000/docs |
| Worker health / metrics | http://127.0.0.1:8081/healthz, http://127.0.0.1:8081/metrics |
| MinIO console | http://127.0.0.1:9001 (user `minioadmin`, password `minioadmin`) |
| PostgreSQL / Valkey | `127.0.0.1:5432`, `127.0.0.1:6379` |

All ports are bound to `127.0.0.1` only. Use the application exactly as in
[3.8](#38-use-the-application), but at **http://127.0.0.1:8080**.

### 4.3 Verify

```bash
WEB_URL=http://127.0.0.1:8080 scripts/smoke-test.sh   # ends with SMOKE TEST PASSED
scripts/dlq-test.sh                                    # ends with DLQ TEST PASSED
```

`dlq-test.sh` intentionally makes the worker log warnings and errors (retries and dead-lettering).
It finds the containers by their fixed names, `ledgerlite-postgres` and `ledgerlite-valkey`.

Other useful commands:

```bash
docker compose logs -f api worker                # follow JSON logs
docker compose logs migrate                      # migration output (alembic: 0001)
docker compose exec postgres psql -U ledgerlite -d ledgerlite -c 'select count(*) from invoices'
```

### 4.4 Nightly report

`report-cron` is not started by `up`; run it on demand:

```bash
docker compose --profile tools run --rm report-cron                    # yesterday (UTC)
docker compose --profile tools run --rm -e REPORT_DATE=2026-12-01 report-cron
```

The JSON is written to MinIO under `reports/usage/` and a row is upserted in `usage_reports`.
Note that `docker compose up --build` does not rebuild profile services; after changing
`report-cron/`, run `docker compose --profile tools build report-cron`.

### 4.5 Rebuild, stop and clean up

```bash
docker compose up -d --build api       # rebuild and restart one service after a code change
docker compose down                    # stop and remove the containers (data is kept)
docker compose down -v                 # also delete the data volumes (database, queue, files)
```

### 4.6 Build and run a single image

```bash
docker build -t ledgerlite/api:local api
docker run --rm -p 8000:8000 -e DATABASE_URL=postgresql+psycopg://user:pass@host:5432/db \
  -e CLOUD_PROVIDER=gcp -e GCP_PROJECT_ID=my-project -e PUBSUB_TOPIC=ledgerlite-jobs \
  ledgerlite/api:local

# Migrations: a run-to-completion container, before a new api/worker version starts
docker run --rm -e DATABASE_URL=postgresql://user:pass@host:5432/db ledgerlite/migrations:local

# web with a different api location
docker run --rm -p 8080:8080 -e API_UPSTREAM=http://my-api.internal:8000 ledgerlite/web:local
```

The web image is built once and works everywhere, because the browser calls `/api` on its own origin.
To call an API on another origin instead, build with `--build-arg VITE_API_BASE_URL=https://api.example.com`
and set `CORS_ORIGINS` on the api.

### 4.7 If something fails

| Symptom | Cause and fix |
|---|---|
| `port is already allocated` / `address already in use` | The local run from section 3 (or another service) holds the port. Stop it (`docker rm -f ledgerlite-postgres ledgerlite-valkey ledgerlite-minio`, Ctrl+C the api/worker/web) before `docker compose up` |
| `container name "/ledgerlite-postgres" is already in use` | A container from section 3.3 is still there. Remove it with the command above |
| `api` or `worker` stays in `Created`/`Waiting` | A dependency is not ready. Run `docker compose ps -a` and `docker compose logs migrate minio-init` |
| `migrate` exited with a non-zero code | Read `docker compose logs migrate`; usually the database is not reachable or `DATABASE_URL` is wrong |
| Upload through the web UI returns `413` | A proxy in front of web is limiting the body size; allow at least 11 MB |
| Worker: `No usable TTF font found` | Only when you replace the base image; the provided image includes `font-dejavu` |
| Changes to a component are not picked up | Rebuild it: `docker compose up -d --build <service>` |

---

## 5. Run it on Kubernetes (Helm)

One `helm install` runs the whole application on a Kubernetes cluster: web, api, worker, migrations,
nightly report, and PostgreSQL, Valkey and MinIO. The chart and images are public, so you do **not**
need to clone this repository or build anything.

[![Artifact Hub](https://img.shields.io/badge/Artifact%20Hub-ledger--lite-417598)](https://artifacthub.io/packages/helm/ledger-lite/ledger-lite)

### 5.1 Prerequisites

- A Kubernetes cluster **1.30 or newer**, with `amd64` or `arm64` nodes (k3s, kind, EKS, GKE, AKS, ...)
- A default StorageClass (`kubectl get storageclass` shows one marked `(default)`)
- About 1.5 GiB of free memory on the cluster
- `kubectl`, and `helm` 3.14 or newer
- Optional: metrics-server, for autoscaling

### 5.2 Install

Name your cluster once; every command below uses it.

```bash
kubectl config get-contexts          # pick the name of your cluster
CTX=my-cluster                       # <- replace with that name
```

For a cluster that has its own kubeconfig file (k3s), also point to the file:

```bash
export KUBECONFIG=/etc/rancher/k3s/k3s.yaml
CTX=default
```

Install and wait until everything is ready (a few minutes the first time, while images download):

```bash
helm install ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0 \
  --namespace ledgerlite --create-namespace \
  --wait --wait-for-jobs --timeout 10m --kube-context "$CTX"
```

### 5.3 Check that it works

```bash
helm test ledger-lite --namespace ledgerlite --logs --kube-context "$CTX"
kubectl get pods --namespace ledgerlite --context "$CTX"
```

The test creates one invoice, uploads a receipt and downloads the generated PDF. It ends with
`LedgerLite is working.` Pods are `Running`, and the migration, setup and test pods `Completed`.

### 5.4 Open the application

```bash
kubectl port-forward --address 127.0.0.1 --namespace ledgerlite service/ledger-lite-web 8080:8080 --context "$CTX"
```

Leave it running and open **http://127.0.0.1:8080**.

> **There is no authentication.** Anyone who can reach the application sees every invoice.

To use a hostname instead, enable an Ingress or a Gateway API HTTPRoute. For an Ingress
(change the class and host to yours):

```bash
helm upgrade ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0 \
  --namespace ledgerlite --reuse-values --kube-context "$CTX" \
  --set ingress.enabled=true --set ingress.className=nginx --set ingress.host=ledgerlite.example.com \
  --set-string 'ingress.annotations.nginx\.ingress\.kubernetes\.io/proxy-body-size=11m'
```

For an HTTPRoute (use your Gateway's name and namespace, from `kubectl get gateway -A`):

```bash
helm upgrade ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0 \
  --namespace ledgerlite --reuse-values --kube-context "$CTX" \
  --set httpRoute.enabled=true \
  --set 'httpRoute.parentRefs[0].name=envoy-gateway' \
  --set 'httpRoute.parentRefs[0].namespace=envoy-gateway-system' \
  --set 'httpRoute.hostnames[0]=ledgerlite.test'
```

Point the hostname at the Ingress or Gateway address (DNS, or a line in `/etc/hosts`).

### 5.5 Use your own database, cache, storage or a cloud

The bundled services suit development and testing. Put your settings in a `my-values.yaml` file and
add `-f my-values.yaml` to the install command:

| You want | See |
|---|---|
| Your own PostgreSQL, Valkey/Redis or S3-compatible storage | [chart README](ledger-lite-releases/helm-chart/README.md#choose-your-services) |
| AWS (S3 + SQS), Google Cloud (Storage + Pub/Sub) or Azure (Blob + Service Bus) | the same page, under AWS, Google Cloud and Azure |
| All settings | `helm show values oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0` |

The cloud settings have not been tested against real cloud accounts.

### 5.6 Remove

```bash
helm uninstall ledger-lite --namespace ledgerlite --kube-context "$CTX"
```

This keeps your data and generated passwords, so installing again brings everything back. To delete
them too:

```bash
kubectl delete secret ledger-lite-credentials --namespace ledgerlite --context "$CTX"
kubectl delete pvc --namespace ledgerlite -l app.kubernetes.io/instance=ledger-lite --context "$CTX"
kubectl delete namespace ledgerlite --context "$CTX"
```

### 5.7 If something fails

| Symptom | Cause and fix |
|---|---|
| `cannot reuse a name that is still in use` | It is already installed. Use `helm upgrade`, or remove it (5.6) |
| Pods stay `Pending` | No default StorageClass, or not enough memory: `kubectl describe pod <name> -n ledgerlite --context "$CTX"` |
| api and worker stay in `Init` | Migrations have not finished: `kubectl logs job/ledger-lite-migrations-1 -c wait-for-database -n ledgerlite --context "$CTX"` |
| `password authentication failed` | Old data volumes with a new password Secret. Remove both (5.6) and install again |

Plain Kustomize manifests for a single-node k3s cluster are also available in
[`ledger-lite-releases/kubernetes-manifests/`](ledger-lite-releases/kubernetes-manifests/README.md),
as an alternative to the chart. Do not use both in the same namespace.

---

## 6. Unit tests

None of the unit tests needs Postgres, Valkey, MinIO or a cloud account. Run them from the
repository root after the one-time setup in [3.2](#32-one-time-setup-terminal-1).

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

1. `alembic upgrade head` runs as a Job **while the old version is still serving**. Every migration
   must be backward compatible (expand first, contract in a later release): see the
   [runbook](docs/runbook.md#migration-rule-always-backward-compatible-expand-then-contract).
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

The `web` and `worker` Dockerfiles cross-compile and need BuildKit (`docker buildx`, included in
standard Docker installs).

The Dockerfiles in this repository already follow these points ([section 4](#4-run-it-with-docker)).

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

## 9. Known limitations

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
