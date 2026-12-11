# LedgerLite on Kubernetes (local k3s)

Plain manifests with Kustomize for a single-node k3s cluster, `CLOUD_PROVIDER=local`:
PostgreSQL, Valkey and MinIO run inside the cluster, so no cloud account is needed.

Browser → Envoy Gateway (`ledgerlite.test`) → `/api` → **api**, `/` → **web**.
api → PostgreSQL, Valkey (cache + queue), MinIO. **worker** consumes the queue.

## Layout (apply in this order)

| Order | Directory | Contents |
|---|---|---|
| 1 | `00-base/` | Namespace (`restricted` Pod Security), ServiceAccounts, `app-config`, Secrets |
| 2 | `04-network/` | Default-deny NetworkPolicies and allow rules, HTTPRoute |
| 3 | `01-data/` | PostgreSQL 19, Valkey 9.2, MinIO (StatefulSets + PVCs) |
| 4 | `02-jobs/` | `minio-init` (bucket, app user, policy) and `migrations` Jobs |
| 5 | `03-apps/` | api (HPA 2–4, PDB), worker (StatefulSet), web (2, PDB), report-cron (CronJob) |
| 6 | `05-observability/` | ServiceMonitors and alert rules |

## Prerequisites

- k3s with the default `local-path` StorageClass and metrics-server
- Envoy Gateway with a Gateway `envoy-gateway` in `envoy-gateway-system` (HTTP :80, routes from all namespaces)
- Prometheus Operator CRDs (only for `05-observability`; Prometheus selects `release: prometheus`)
- Docker, `openssl`, `sudo`

## Always name the cluster

Never rely on the current context. Every command below uses:

```bash
KC=/etc/rancher/k3s/k3s.yaml
# written out as: --kubeconfig "$KC" --context default
```

## Deploy

Run from this directory.

### 1. Build the images and load them into k3s

No registry is used. The tag is the git commit the images are built from.

```bash
TAG=f4acfa7    # must match "newTag" in 02-jobs/ and 03-apps/kustomization.yaml
for c in api worker web migrations report-cron; do
  docker build -t ledgerlite/$c:$TAG ../../$c
  docker save ledgerlite/$c:$TAG | sudo k3s ctr -n k8s.io images import -
done
```

### 2. Create the secrets

```bash
./generate-secrets.sh
```

This writes random passwords to `00-base/secrets/*.env`. Those files are **gitignored**; only the
`*.env.example` files are committed. Keep a copy somewhere safe: Postgres stores its passwords on
first start, so new ones will not match an existing database.

### 3. Apply

```bash
KC=/etc/rancher/k3s/k3s.yaml
kubectl apply -k 00-base    --kubeconfig "$KC" --context default
kubectl apply -k 04-network --kubeconfig "$KC" --context default
kubectl apply -k 01-data    --kubeconfig "$KC" --context default
for s in postgres valkey minio; do
  kubectl rollout status statefulset/$s -n ledgerlite --timeout=240s --kubeconfig "$KC" --context default
done

kubectl apply -k 02-jobs --kubeconfig "$KC" --context default
kubectl wait --for=condition=complete job/minio-init job/migrations -n ledgerlite --timeout=300s --kubeconfig "$KC" --context default

kubectl apply -k 03-apps          --kubeconfig "$KC" --context default
kubectl apply -k 05-observability --kubeconfig "$KC" --context default
kubectl get pods -n ledgerlite --kubeconfig "$KC" --context default
```

### 4. Open the application

Add to `/etc/hosts` (the address is the Gateway's, see `kubectl get gateway -A`):

```
10.30.1.1  ledgerlite.test
```

Then open **http://ledgerlite.test**. There is no TLS and **no authentication**: keep it local.

## Verify

Through the Gateway (works without the `/etc/hosts` entry):

```bash
curl -s --resolve ledgerlite.test:80:10.30.1.1 http://ledgerlite.test/api/invoices
```

End to end, with health and metrics checks. `/healthz` and `/metrics` are not exposed on the Gateway,
so on a single-node cluster use the pod IPs from the node itself:

```bash
KC=/etc/rancher/k3s/k3s.yaml
API=$(kubectl get pods -n ledgerlite -l app.kubernetes.io/name=api -o jsonpath='{.items[0].status.podIP}' --kubeconfig "$KC" --context default)
WK=$(kubectl get pod worker-0 -n ledgerlite -o jsonpath='{.status.podIP}' --kubeconfig "$KC" --context default)
API_URL=http://$API:8000 WORKER_URL=http://$WK:8081 WEB_URL= ../../scripts/smoke-test.sh
```

(`scripts/dlq-test.sh` is written for Docker and does not run against Kubernetes.)

Run the nightly report now:

```bash
kubectl create job report-manual --from=cronjob/report-cron -n ledgerlite --kubeconfig "$KC" --context default
kubectl logs job/report-manual -n ledgerlite --kubeconfig "$KC" --context default
```

## Changing things

Edit the file, preview, then apply the same directory:

```bash
kubectl diff  -k 03-apps --kubeconfig "$KC" --context default
kubectl apply -k 03-apps --kubeconfig "$KC" --context default
```

- **New application version:** build and import with a new `TAG`, change `newTag` in `02-jobs/` and
  `03-apps/`, then delete the old migrations Job (Jobs are immutable), apply `02-jobs`, wait, and
  apply `03-apps`:
  `kubectl delete job migrations minio-init -n ledgerlite --kubeconfig "$KC" --context default`
- **`app-config` or a Secret changed:** their names are fixed, so pods do not restart by themselves.
  Apply `00-base`, then `kubectl rollout restart deployment/api statefulset/worker -n ledgerlite ...`.

## Design notes

- **Security:** non-root, `seccompProfile: RuntimeDefault`, all capabilities dropped, read-only root
  filesystems, no ServiceAccount tokens, default-deny networking.
- **Database roles:** `ledgerlite_owner` (migrations, DDL) and `ledgerlite_app` (data only).
  They are created by `01-data/initdb-roles.sh` on the first start of an empty volume.
- **MinIO:** the application uses its own user, limited to read and write in one bucket.
- **worker is a StatefulSet** so its name is stable: the local queue recovers in-flight jobs only for
  the same worker ID. Do not scale it with an HPA.
- **Images:** exact tags; MinIO images are pinned by digest (free tier publishes only `latest`).
- **Not production:** single node (no real high availability), data on `local-path` volumes with no
  backups, plain HTTP.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| `ErrImagePull` / `ImagePullBackOff` on `ledgerlite/*` | The image was not imported, or the tag differs from `newTag`. Repeat step 1 |
| `kubectl port-forward` fails with `lookup localhost: no such host` | `/etc/hosts` on the node lacks `127.0.0.1 localhost`. Add it, or use pod IPs as above |
| api not Ready, log says `readiness check failed` | PostgreSQL is unreachable: check `postgres-0` and the NetworkPolicies |
| `password authentication failed` | The secrets were regenerated after the database was initialised. Restore the old `.env` files, or delete the data (below) |
| `ledgerlite.test` does not resolve | The `/etc/hosts` line is missing |
| A receipt shows `failed` | `last_error` in `GET /api/receipts/<id>` and the worker log |

## Remove

```bash
kubectl delete -k 05-observability --kubeconfig "$KC" --context default
kubectl delete namespace ledgerlite --kubeconfig "$KC" --context default   # also deletes ALL data
```
