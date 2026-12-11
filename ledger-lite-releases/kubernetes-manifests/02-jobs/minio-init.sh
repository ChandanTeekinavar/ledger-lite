#!/bin/sh
# Idempotent: creates the bucket, a bucket-scoped policy and the application user.
set -eu
# A new pod can start before its network rules are programmed, so retry the first connection.
tries=0
until mc alias set local http://minio:9000 "$MINIO_ROOT_USER" "$MINIO_ROOT_PASSWORD" >/dev/null 2>&1; do
  tries=$((tries + 1))
  if [ "$tries" -ge 60 ]; then
    echo "MinIO is not reachable" >&2
    exit 1
  fi
  sleep 2
done
mc mb --ignore-existing local/ledgerlite-receipts
mc admin user add local "$AWS_ACCESS_KEY_ID" "$AWS_SECRET_ACCESS_KEY"
mc admin policy create local ledgerlite-app /scripts/app-policy.json
# attach fails when the policy is already attached, so check the result instead of the exit code
mc admin policy attach local ledgerlite-app --user "$AWS_ACCESS_KEY_ID" || true
mc admin user info local "$AWS_ACCESS_KEY_ID" | grep -q ledgerlite-app
echo "minio ready: bucket, policy and application user are in place"
