#!/usr/bin/env bash
# Writes 00-base/secrets/*.env with random passwords. The files are gitignored.
# Existing files are never overwritten: Postgres sets its passwords only on first start,
# so regenerating them for a database that already has data would lock the app out.
set -euo pipefail
dir="$(cd "$(dirname "$0")" && pwd)/00-base/secrets"
if compgen -G "$dir/*.env" >/dev/null; then
  echo "secrets already exist in $dir; not overwriting" >&2
  exit 0
fi
umask 077
rand() { openssl rand -hex 24; }   # hex only, so it is safe inside URLs
pg=$(rand); owner=$(rand); app=$(rand); vk=$(rand); mroot=$(rand); mapp=$(rand)
printf 'POSTGRES_PASSWORD=%s\nOWNER_PASSWORD=%s\nAPP_PASSWORD=%s\n' "$pg" "$owner" "$app" >"$dir/postgres.env"
printf 'DATABASE_URL=postgresql+psycopg://ledgerlite_owner:%s@postgres:5432/ledgerlite\n' "$owner" >"$dir/db-owner.env"
printf 'DATABASE_URL=postgresql+psycopg://ledgerlite_app:%s@postgres:5432/ledgerlite\n' "$app" >"$dir/db-app.env"
printf 'VALKEY_PASSWORD=%s\n' "$vk" >"$dir/valkey.env"
printf 'REDIS_URL=redis://:%s@valkey:6379/0\n' "$vk" >"$dir/redis-app.env"
printf 'MINIO_ROOT_USER=ledgerlite-admin\nMINIO_ROOT_PASSWORD=%s\n' "$mroot" >"$dir/minio-root.env"
printf 'AWS_ACCESS_KEY_ID=ledgerlite-app\nAWS_SECRET_ACCESS_KEY=%s\n' "$mapp" >"$dir/minio-app.env"
echo "secrets written to $dir"
