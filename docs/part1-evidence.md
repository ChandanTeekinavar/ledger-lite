# Part 1 evidence: LedgerLite 0.2.0

Raw output, linux/amd64. Trivy 0.77.0, hadolint 2.14.0, kubeconform 0.7.0. Helm chart tested on PostgreSQL 17.12.

## `docker images | grep ledger-lite` (0.2.0)

```
ghcr.io/chandanteekinavar/ledger-lite-report-cron    0.2.0                                      141MB
ghcr.io/chandanteekinavar/ledger-lite-migrations     0.2.0                                      87.6MB
ghcr.io/chandanteekinavar/ledger-lite-web            0.2.0                                      28MB
ghcr.io/chandanteekinavar/ledger-lite-worker         0.2.0                                      150MB
ghcr.io/chandanteekinavar/ledger-lite-api            0.2.0                                      202MB
```

## hadolint

```
api/Dockerfile: no findings (exit 0)
web/Dockerfile: no findings (exit 0)
worker/Dockerfile: no findings (exit 0)
migrations/Dockerfile: no findings (exit 0)
report-cron/Dockerfile: no findings (exit 0)
```

## trivy image (all severities)

```
$ trivy image ghcr.io/chandanteekinavar/ledger-lite-api:0.2.0
  total 0 CRITICAL=0 HIGH=0 MEDIUM=0 LOW=0 UNKNOWN=0
$ trivy image ghcr.io/chandanteekinavar/ledger-lite-worker:0.2.0
  total 0 CRITICAL=0 HIGH=0 MEDIUM=0 LOW=0 UNKNOWN=0
$ trivy image ghcr.io/chandanteekinavar/ledger-lite-web:0.2.0
  total 0 CRITICAL=0 HIGH=0 MEDIUM=0 LOW=0 UNKNOWN=0
$ trivy image ghcr.io/chandanteekinavar/ledger-lite-migrations:0.2.0
  total 0 CRITICAL=0 HIGH=0 MEDIUM=0 LOW=0 UNKNOWN=0
$ trivy image ghcr.io/chandanteekinavar/ledger-lite-report-cron:0.2.0
  total 0 CRITICAL=0 HIGH=0 MEDIUM=0 LOW=0 UNKNOWN=0
```

## Bundled third-party images (HIGH and CRITICAL)

```
postgres:17.12-alpine3.25 CRITICAL=1 HIGH=25 packages: {'stdlib': 26}
valkey/valkey:9.2.1-alpine3.24 CRITICAL=0 HIGH=3 packages: {'busybox': 1, 'busybox-binsh': 1, 'ssl_client': 1}
```

These come from upstream builds (`gosu` in postgres, `busybox` in valkey) and are fixed only by new upstream images.

## helm lint --strict

```
==> Linting ledger-lite-releases/helm-chart
[INFO] Chart.yaml: icon is recommended

1 chart(s) linted, 0 chart(s) failed
```

## helm template | kubeconform -strict

```
default values                         Summary: 38 resources found - Valid: 38, Invalid: 0, Errors: 0, Skipped: 0
all-options-values.yaml                Summary: 43 resources found - Valid: 43, Invalid: 0, Errors: 0, Skipped: 0
aws-values.yaml                        Summary: 30 resources found - Valid: 30, Invalid: 0, Errors: 0, Skipped: 0
azure-values.yaml                      Summary: 30 resources found - Valid: 30, Invalid: 0, Errors: 0, Skipped: 0
bundled-existing-secrets-values.yaml   Summary: 34 resources found - Valid: 34, Invalid: 0, Errors: 0, Skipped: 0
existing-secrets-values.yaml           Summary: 18 resources found - Valid: 18, Invalid: 0, Errors: 0, Skipped: 0
external-values.yaml                   Summary: 21 resources found - Valid: 21, Invalid: 0, Errors: 0, Skipped: 0
gcp-values.yaml                        Summary: 30 resources found - Valid: 30, Invalid: 0, Errors: 0, Skipped: 0
```

## trivy config (HIGH and CRITICAL)

One finding, a false positive: KSV-0109 on the ConfigMap `ledger-lite-postgres-initdb`. Its SQL contains
the word `PASSWORD` but only psql variables; the passwords come from a Secret.
