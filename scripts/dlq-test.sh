#!/usr/bin/env bash
# Verifies retries and the dead-letter path in LOCAL mode (CLOUD_PROVIDER=local).
#
#   1. A job whose receipt file is missing from storage: the worker retries it, and after
#      MAX_ATTEMPTS (default 3) it lands in "<QUEUE_NAME>:dlq" and the receipt is marked failed.
#   2. A poison (unparseable) message goes straight to the DLQ.
#
# Uses the containers started from the README (docker exec into Postgres and Valkey).
# Needs: bash, curl, python3, docker. Expect it to take ~20s with the default backoff.
set -euo pipefail

API_URL="${API_URL:-http://127.0.0.1:8000}"
PG_CONTAINER="${PG_CONTAINER:-ledgerlite-postgres}"
VALKEY_CONTAINER="${VALKEY_CONTAINER:-ledgerlite-valkey}"
QUEUE_NAME="${QUEUE_NAME:-ledgerlite-jobs}"
MAX_ATTEMPTS="${MAX_ATTEMPTS:-3}"
TIMEOUT_SECONDS="${TIMEOUT_SECONDS:-90}"

ok()   { printf '  \033[32mPASS\033[0m %s\n' "$*"; }
fail() { printf '  \033[31mFAIL\033[0m %s\n' "$*" >&2; exit 1; }
psql_q() { docker exec -i "$PG_CONTAINER" psql -U ledgerlite -d ledgerlite -tAc "$1"; }
vk()     { docker exec -i "$VALKEY_CONTAINER" valkey-cli "$@"; }
dlq_has() { grep -q -- "$1" <<<"$(vk LRANGE "$QUEUE_NAME:dlq" 0 -1)"; }  # capture first (pipefail-safe)

echo "1. Retry then dead-letter (missing receipt object)"
invoice_id=$(curl -sf -X POST "$API_URL/api/invoices" -H 'Content-Type: application/json' \
  -d '{"customer_name":"DLQ Test","amount":"1.00"}' | python3 -c 'import json,sys;print(json.load(sys.stdin)["id"])')
receipt_id=$(python3 -c 'import uuid;print(uuid.uuid4())')
psql_q "INSERT INTO receipts (id, invoice_id, filename, content_type, size_bytes, sha256, object_key)
        VALUES ('$receipt_id', '$invoice_id', 'missing.png', 'image/png', 1, repeat('0', 64),
                'receipts/does-not-exist/missing.png')" >/dev/null
vk LPUSH "$QUEUE_NAME" "{\"job_id\":\"dlq-test-$receipt_id\",\"type\":\"receipt.pdf\",\"receipt_id\":\"$receipt_id\",\"attempt\":1}" >/dev/null
ok "queued job for receipt $receipt_id whose file does not exist"

deadline=$((SECONDS + TIMEOUT_SECONDS))
until dlq_has "$receipt_id"; do
  (( SECONDS < deadline )) || fail "job did not reach $QUEUE_NAME:dlq within ${TIMEOUT_SECONDS}s"
  sleep 1
done
entry=$(grep -m1 -- "$receipt_id" <<<"$(vk LRANGE "$QUEUE_NAME:dlq" 0 -1)")
attempt=$(python3 -c 'import json,sys;print(json.loads(sys.argv[1])["attempt"])' "$entry")
[[ "$attempt" == "$MAX_ATTEMPTS" ]] && ok "job in $QUEUE_NAME:dlq after $attempt attempts" \
  || fail "job dead-lettered at attempt $attempt (expected $MAX_ATTEMPTS)"

row=$(psql_q "SELECT pdf_status || '|' || attempts FROM receipts WHERE id = '$receipt_id'")
[[ "$row" == "failed|$MAX_ATTEMPTS" ]] && ok "receipt marked failed with attempts=$MAX_ATTEMPTS" \
  || fail "receipt row is '$row' (expected failed|$MAX_ATTEMPTS)"
status=$(curl -sf "$API_URL/api/receipts/$receipt_id" | python3 -c 'import json,sys;d=json.load(sys.stdin);print(d["pdf_status"], "-", d["last_error"])')
ok "API reports: $status"

echo "2. Poison message"
marker="poison-$(date +%s%N)"
vk LPUSH "$QUEUE_NAME" "this is not json $marker" >/dev/null
deadline=$((SECONDS + 30))
until dlq_has "$marker"; do
  (( SECONDS < deadline )) || fail "poison message did not reach the DLQ"
  sleep 1
done
ok "poison message dead-lettered immediately"

printf '\n\033[32mDLQ TEST PASSED\033[0m  (inspect: docker exec %s valkey-cli LRANGE %s:dlq 0 -1)\n' "$VALKEY_CONTAINER" "$QUEUE_NAME"
