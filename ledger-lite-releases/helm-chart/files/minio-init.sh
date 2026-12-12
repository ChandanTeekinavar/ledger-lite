#!/bin/sh
# Idempotent: creates the bucket, a bucket-scoped policy and the application user.
set -eu
tries=0
until mc alias set local "$MINIO_URL" "$MINIO_ROOT_USER" "$MINIO_ROOT_PASSWORD" >/dev/null 2>&1; do
  tries=$((tries + 1))
  [ "$tries" -lt 90 ] || { echo "MinIO is not reachable" >&2; exit 1; }
  sleep 2
done
mc mb --ignore-existing "local/$BUCKET"
mc admin user add local "$APP_USER" "$APP_PASSWORD"
mc admin policy create local ledgerlite-app /scripts/policy.json
# attach fails when the policy is already attached, so check the result instead of the exit code
mc admin policy attach local ledgerlite-app --user "$APP_USER" || true
mc admin user info local "$APP_USER" | grep -q ledgerlite-app
echo "minio ready: bucket, policy and application user are in place"
