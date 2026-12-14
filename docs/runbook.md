# LedgerLite runbook

Commands use the chart's default names with release `ledger-lite`. Name the cluster on every command:
`--context <name>` for `kubectl`, `--kube-context <name>` for `helm`.

## Deploy and upgrade

```bash
helm upgrade --install ledger-lite oci://ghcr.io/chandanteekinavar/charts/ledger-lite --version 0.2.0 \
  -n ledgerlite --create-namespace --wait --wait-for-jobs --timeout 10m -f my-values.yaml --kube-context <name>
helm test ledger-lite -n ledgerlite --logs --kube-context <name>
```

Back up the database before an upgrade that contains a migration.

## Migration rule: always backward compatible (expand, then contract)

During `helm upgrade` the migrations Job changes the schema **while the old api and worker pods are
still serving**. New pods wait for the migration; old pods do not stop. So every migration must work
with the release that is already running.

| Change | Release N (expand) | Release N+1 (contract) |
|---|---|---|
| Add a column | Add it as nullable or with a default | Add `NOT NULL` once every writer fills it |
| Rename a column | Add the new one, write both, backfill | Read the new one only, drop the old |
| Drop a column or table | Stop using it in code | Drop it |
| Change a type | Add a new column, write both, backfill | Switch reads, drop the old |

Never in one release: drop, rename, narrow a type, or add `NOT NULL` without a default. Create indexes
on large tables with `CONCURRENTLY`. The contract step ships only after release N is everywhere and a
rollback to N-1 is no longer needed.

## Roll back

```bash
helm history ledger-lite -n ledgerlite --kube-context <name>
helm rollback ledger-lite <revision> -n ledgerlite --wait --kube-context <name>
```

Rollback does **not** undo migrations. The old release accepts a newer schema, which is only safe if
the rule above was followed. If a migration damaged data, restore the database instead.

## Passwords and GitOps

The chart generates empty passwords and reads them back from the Secret `ledger-lite-credentials`
with Helm's `lookup`.

| Tool | Generated passwords |
|---|---|
| `helm install` / `upgrade`, Flux `HelmRelease` | Stable: they run a real Helm install, so `lookup` works |
| Argo CD, `helm template \| kubectl apply` | **Change on every sync**: `lookup` returns nothing |

With Argo CD, create the Secrets yourself (or with External Secrets) and name them:

| Value | Secret keys |
|---|---|
| `postgresql.auth.existingSecret` | `postgres-password`, `owner-password`, `app-password` |
| `valkey.auth.existingSecret` | `valkey-password` |
| `minio.auth.existingSecret` | `minio-root-password`, `minio-app-password` |

Use URL-safe characters (letters, digits, `-_.~`): the passwords are put into connection URLs.

## Rotate the database password

External or managed database (with `externalDatabase.existingSecret`):

1. Set the new password on the database user.
2. Update `DATABASE_URL` in the Secret.
3. `kubectl rollout restart deployment/ledger-lite-api statefulset/ledger-lite-worker -n ledgerlite`

Bundled PostgreSQL: the password is stored in the database when the volume is first created, so change
it in both places:

1. `ALTER ROLE ledgerlite_app PASSWORD '<new>';` in the postgres pod.
2. Update `app-password` in the credentials Secret (or your own Secret).
3. `helm upgrade` (generated passwords), then restart api and worker.

## Restore the database

Managed services: restore to a **new** instance at the chosen time, point `externalDatabase` (or the
Secret) at it and upgrade. Record the time taken (RTO) and the data lost (RPO). The bundled PostgreSQL
has no backups.

## Change the PostgreSQL major version

A volume cannot be opened by another major version, and the chart refuses the change. Dump with
`pg_dumpall`, delete the StatefulSet and its volume, upgrade, then restore the dump.

## Base images

Base images are pinned by tag **and digest** in every Dockerfile, so a build does not change under
you. To update, look up the new digest with `docker buildx imagetools inspect <image>:<tag>`, change
the `FROM` line, rebuild and scan. The images also run `apk upgrade` to pick up fixes published after
the base image; rebuild regularly. Base images are not mirrored yet, so a tag removed upstream would
still break a rebuild.
