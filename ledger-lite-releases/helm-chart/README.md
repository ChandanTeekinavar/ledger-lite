# ledger-lite

LedgerLite is a small invoice and receipt application: a React web UI, a FastAPI API, a .NET worker
that turns receipts into PDF summaries, database migrations and a nightly usage report.

```bash
helm install ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0 \
  --namespace ledgerlite --create-namespace --wait --wait-for-jobs
helm test ledger-lite --namespace ledgerlite --logs
kubectl port-forward --namespace ledgerlite service/ledger-lite-web 8080:8080   # http://127.0.0.1:8080
```

From a clone of the repository, replace the `oci://...` reference with `ledger-lite-releases/helm-chart`.

The defaults install **everything** in the cluster: the application plus PostgreSQL, Valkey and MinIO.

> **No authentication.** Anyone who can reach the application sees every invoice. Keep it private or
> put an authenticating proxy in front of it.

## Requirements

- Kubernetes 1.30+ and Helm 3.14+ or 4, on `amd64` or `arm64` nodes
- A default StorageClass (or set `*.persistence.storageClass`)
- Optional: metrics-server (autoscaling), an Ingress controller or Gateway API, Prometheus Operator

## Choose your services

`cloudProvider` selects **both** the object storage and the job queue.

| `cloudProvider` | Storage | Queue |
|---|---|---|
| `local` (default) | S3-compatible: bundled MinIO or your own | Valkey |
| `aws` | S3 | SQS |
| `gcp` | Cloud Storage | Pub/Sub |
| `azure` | Blob Storage | Service Bus |

Mixing one provider's storage with another's queue is not supported by the application.
PostgreSQL and Valkey can be bundled or external with any provider. Valkey is always needed (cache).

The cloud options render and validate, but have **not** been tested against real cloud accounts.

### Your own PostgreSQL

```yaml
postgresql:
  enabled: false
externalDatabase:
  host: db.example.com
  database: ledgerlite
  username: ledgerlite_app
  password: "..."
  migrationsUsername: ledgerlite_owner   # optional: a user with DDL rights
  migrationsPassword: "..."
  sslmode: require
```

The database must exist. With two users, the application user needs read and write access to the
tables the migrations user creates, including `alembic_version`:

```sql
ALTER DEFAULT PRIVILEGES FOR ROLE ledgerlite_owner IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO ledgerlite_app;
```

### Your own Valkey or Redis

```yaml
valkey:
  enabled: false
externalRedis:
  host: redis.example.com
  password: "..."
  tls: true
```

With `cloudProvider: local` it is also the job queue, so use `maxmemory-policy noeviction`.

### Your own S3-compatible storage (queue stays on Valkey)

```yaml
minio:
  enabled: false
externalObjectStorage:
  endpoint: https://s3.ap-south-1.amazonaws.com
  region: ap-south-1
  accessKey: "..."
  secretKey: "..."
config:
  bucket: my-ledgerlite-bucket      # must already exist
```

### Use existing Secrets instead of passwords in values

| Value | Keys the Secret must have |
|---|---|
| `externalDatabase.existingSecret` | `DATABASE_URL` (`postgresql+psycopg://user:pass@host:5432/db`), optionally `MIGRATIONS_DATABASE_URL` |
| `externalRedis.existingSecret` | `REDIS_URL` (`redis://:pass@host:6379/0`) |
| `externalObjectStorage.existingSecret` | `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` |

Percent-encode special characters in URLs. Restart the pods after changing a Secret you manage.

The bundled services can take their passwords from your Secrets too:

| Value | Keys the Secret must have |
|---|---|
| `postgresql.auth.existingSecret` | `postgres-password`, `owner-password`, `app-password` |
| `valkey.auth.existingSecret` | `valkey-password` |
| `minio.auth.existingSecret` | `minio-root-password`, `minio-app-password` |

Use URL-safe characters (letters, digits, `-_.~`) in these: they are put into connection URLs as they
are.

### AWS

```yaml
cloudProvider: aws
config: {bucket: my-bucket, queueName: ledgerlite-jobs}
aws:
  region: ap-south-1
  sqsQueueUrl: https://sqs.ap-south-1.amazonaws.com/123456789012/ledgerlite-jobs   # optional
  sqsDlqUrl: ""                                                                   # optional
api:        {serviceAccount: {annotations: {eks.amazonaws.com/role-arn: "arn:aws:iam::123456789012:role/ledgerlite-api"}}}
worker:     {serviceAccount: {annotations: {eks.amazonaws.com/role-arn: "arn:aws:iam::123456789012:role/ledgerlite-worker"}}}
reportCron: {serviceAccount: {annotations: {eks.amazonaws.com/role-arn: "arn:aws:iam::123456789012:role/ledgerlite-report"}}}
```

With EKS Pod Identity, create associations for the service accounts instead of annotations.
Give the SQS queue a redrive policy with `maxReceiveCount` equal to `config.maxAttempts`.

### Google Cloud

```yaml
cloudProvider: gcp
config: {bucket: my-bucket, maxAttempts: 5}     # Pub/Sub's minimum for a dead-letter policy
gcp:
  projectId: my-project
  pubsubTopic: ledgerlite-jobs
  pubsubSubscription: ledgerlite-jobs-worker    # pull, with a dead-letter policy
api:        {serviceAccount: {annotations: {iam.gke.io/gcp-service-account: api@my-project.iam.gserviceaccount.com}}}
worker:     {serviceAccount: {annotations: {iam.gke.io/gcp-service-account: worker@my-project.iam.gserviceaccount.com}}}
reportCron: {serviceAccount: {annotations: {iam.gke.io/gcp-service-account: report@my-project.iam.gserviceaccount.com}}}
```

### Azure

```yaml
cloudProvider: azure
config: {bucket: my-container, queueName: ledgerlite-jobs}
azure:
  storageAccountUrl: https://myaccount.blob.core.windows.net
  serviceBusNamespace: mynamespace.servicebus.windows.net
api:
  podLabels: {azure.workload.identity/use: "true"}
  serviceAccount: {annotations: {azure.workload.identity/client-id: "<client-id>"}}
# repeat both for worker; for reportCron too
```

No cloud access keys are used: the identity comes from the platform. The permissions each component
needs are listed in the
[repository README](https://github.com/ChandanTeekinavar/ledger-lite#cloud-permissions-per-component).

## Expose the application

Both are off by default. `/api` goes to the api and everything else to the web UI.

```yaml
ingress:
  enabled: true
  className: nginx
  host: ledgerlite.example.com
  annotations:
    nginx.ingress.kubernetes.io/proxy-body-size: 11m   # uploads are up to 10 MB
```

```yaml
httpRoute:
  enabled: true
  parentRefs: [{name: my-gateway, namespace: gateway-system}]
  hostnames: [ledgerlite.example.com]
```

A k3s example with Envoy Gateway and Prometheus is in `examples/k3s-envoy-gateway.yaml`.

## Passwords, upgrades and removal

- Passwords left empty are generated on first install and stored in the Secret
  `<release>-ledger-lite-credentials` (`<release>-credentials` if the release name contains
  `ledger-lite`). It is reused on upgrade and **kept** on uninstall, together with the data volumes.
- **Argo CD**, and anything else that runs `helm template`, cannot read that Secret back and would
  generate new passwords on every sync. Use `*.auth.existingSecret` or set the passwords. Flux is not
  affected, because it runs a real Helm install.
- Upgrades: a migrations Job runs, and new api and worker pods wait for it before starting. Old pods
  keep serving, so migrations must be backward compatible: see the
  [runbook](https://github.com/ChandanTeekinavar/ledger-lite/blob/main/docs/runbook.md).

## Upgrading from 0.1.0

The bundled PostgreSQL changed from 19 to 17, the version managed cloud services offer. A 19 volume
cannot be opened by 17, so the upgrade stops with an error. Either keep 19:

```yaml
postgresql:
  image: {tag: 19.0-alpine3.25, digest: ""}
```

or dump the database, remove the release and its data (below), install 0.2.0 and restore.

- Remove everything, including data:

```bash
helm uninstall ledger-lite -n ledgerlite
kubectl delete secret ledger-lite-credentials -n ledgerlite
kubectl delete pvc -n ledgerlite -l app.kubernetes.io/instance=ledger-lite
```

## Main values

| Value | Default | Description |
|---|---|---|
| `cloudProvider` | `local` | `local`, `aws`, `gcp`, `azure` |
| `config.bucket` / `config.queueName` | `ledgerlite-receipts` / `ledgerlite-jobs` | Storage bucket and queue |
| `config.maxAttempts` | `3` | Deliveries before a job is dead-lettered |
| `postgresql.enabled`, `valkey.enabled`, `minio.enabled` | `true` | Bundled services |
| `*.persistence.size` / `.storageClass` | 2Gi, 1Gi, 5Gi / default | Volumes of the bundled services |
| `api.autoscaling.*` | 2 to 4 replicas at 75% CPU | HorizontalPodAutoscaler |
| `worker.replicaCount` / `web.replicaCount` | `1` / `2` | Replicas |
| `*.image.repository` / `.tag` | GHCR / chart `appVersion` | Application images |
| `*.resources` | see `values.yaml` | Requests and limits |
| `*.image.digest` | empty | Deploy one exact build (`sha256:...`) |
| `api.topologySpread.*` / `web.topologySpread.*` | on, hostname, `ScheduleAnyway` | Spread replicas over nodes |
| `ingress.enabled`, `httpRoute.enabled` | `false` | Exposure |
| `networkPolicy.enabled` | `true` | Only this release can reach the bundled services |
| `metrics.serviceMonitor.enabled`, `metrics.prometheusRule.enabled` | `false` | Prometheus Operator |
| `dnsConfig` | `ndots: 2` | See the comment in `values.yaml` |
| `reportCron.enabled` / `.schedule` | `true` / `15 0 * * *` | Nightly report (UTC) |

Every value is described in [`values.yaml`](values.yaml) and checked by `values.schema.json`.

## Security

Non-root, read-only root filesystems, all capabilities dropped, `RuntimeDefault` seccomp and no
ServiceAccount tokens, so the chart works in namespaces that enforce the `restricted` Pod Security
Standard. The bundled PostgreSQL uses separate users for migrations and the application, and the
application's MinIO user can only read and write its own bucket.

## Limitations

- The bundled services are single replicas without backups. Use managed services in production.
- Without TLS settings of your own, traffic is plain HTTP.
- The web image's proxy accepts uploads up to 11 MB; `api.maxUploadMb` above 10 also needs an Ingress
  or Gateway route that sends `/api` directly to the api.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| api and worker stay in `Init` | Migrations have not finished: `kubectl logs job/<release>-migrations-<revision> -c wait-for-database` |
| Migrations Job `Failed` (15 minute limit) | The database was unreachable. Fix the settings and run `helm upgrade` again |
| `ImagePullBackOff` | The images are not public or the tag does not exist |
| `password authentication failed` after reinstall | The data volume is older than the Secret. Delete both, as above |
| `helm test` fails | `kubectl logs <release>-ledger-lite-test -n <namespace>` shows the failing step |
