#!/usr/bin/env bash
# End-to-end smoke test for a running LedgerLite stack.
#
#   scripts/smoke-test.sh
#   API_URL=https://app.example.com WORKER_URL= WEB_URL= scripts/smoke-test.sh   # e.g. against an ingress
#
# Checks: api health/readiness/metrics, worker health/metrics, (optional) web + /api proxy,
# create invoice, upload a generated PNG receipt, wait for the worker to produce the PDF,
# download it and verify it is a PDF.
#
# Needs: bash, curl, python3. Exit code 0 = all checks passed.
set -euo pipefail

API_URL="${API_URL:-http://127.0.0.1:8000}"
WORKER_URL="${WORKER_URL-http://127.0.0.1:8081}"   # set empty to skip worker endpoint checks
WEB_URL="${WEB_URL-http://127.0.0.1:5173}"         # set empty to skip web checks
TIMEOUT_SECONDS="${TIMEOUT_SECONDS:-60}"
OUT_DIR="${OUT_DIR:-$(mktemp -d)}"
mkdir -p "$OUT_DIR"

pass=0
ok()   { pass=$((pass + 1)); printf '  \033[32mPASS\033[0m %s\n' "$*"; }
fail() { printf '  \033[31mFAIL\033[0m %s\n' "$*" >&2; exit 1; }
step() { printf '\n\033[1m%s\033[0m\n' "$*"; }
# Capture first, then match: `curl | grep -q` breaks under pipefail (SIGPIPE when grep exits early).
fetch() { curl -sf --max-time 10 "$1" || true; }
contains() { grep -Eq -- "$2" <<<"$1"; }
json() { python3 -c 'import json,sys; d=json.load(sys.stdin); print(eval(sys.argv[1], {}, {"d": d}))' "$1"; }

expect_status() { # url expected_status
  local code
  code=$(curl -s -o /dev/null -w '%{http_code}' --max-time 10 "$1") || true
  [[ "$code" == "$2" ]] || fail "$1 returned HTTP $code (expected $2)"
  ok "$1 -> $code"
}

step "1. API health"
expect_status "$API_URL/healthz" 200
expect_status "$API_URL/readyz" 200
contains "$(fetch "$API_URL/metrics")" '^ledgerlite_http_requests_total' \
  && ok "$API_URL/metrics exposes ledgerlite_http_requests_total" || fail "api metrics missing"

if [[ -n "$WORKER_URL" ]]; then
  step "2. Worker health"
  expect_status "$WORKER_URL/healthz" 200
  contains "$(fetch "$WORKER_URL/metrics")" '^ledgerlite_worker_jobs_total' \
    && ok "$WORKER_URL/metrics exposes ledgerlite_worker_jobs_total" || fail "worker metrics missing"
fi

if [[ -n "$WEB_URL" ]]; then
  step "3. Web"
  contains "$(fetch "$WEB_URL/")" '<div id="root">' && ok "$WEB_URL/ serves the app" || fail "web not serving"
  expect_status "$WEB_URL/api/invoices" 200
fi

step "4. Create invoice"
invoice=$(curl -sf -X POST "$API_URL/api/invoices" -H 'Content-Type: application/json' \
  -d "{\"customer_name\":\"Smoke Test $(date +%s)\",\"amount\":\"1234.50\",\"currency\":\"INR\",\"description\":\"smoke test\"}") \
  || fail "create invoice failed"
invoice_id=$(json 'd["id"]' <<<"$invoice")
ok "invoice $(json 'd["number"]' <<<"$invoice") ($invoice_id)"

step "5. Upload receipt"
receipt_png="$OUT_DIR/receipt.png"
python3 - "$receipt_png" <<'PY'
import struct, sys, zlib
w, h = 240, 140
rows = b"".join(b"\x00" + bytes(v for x in range(w) for v in (x % 256, (y * 2) % 256, 160)) for y in range(h))
def chunk(t, data): return struct.pack(">I", len(data)) + t + data + struct.pack(">I", zlib.crc32(t + data) & 0xFFFFFFFF)
png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)) + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b"")
open(sys.argv[1], "wb").write(png)
PY
upload=$(curl -s -w '\n%{http_code}' -X POST "$API_URL/api/invoices/$invoice_id/receipts" \
  -F "file=@$receipt_png;type=image/png")
code=$(tail -n1 <<<"$upload"); body=$(sed '$d' <<<"$upload")
[[ "$code" == "202" ]] || fail "upload returned HTTP $code: $body"
receipt_id=$(json 'd["id"]' <<<"$body")
ok "receipt $receipt_id accepted (status $(json 'd["pdf_status"]' <<<"$body"))"

step "6. Wait for the worker to generate the PDF (timeout ${TIMEOUT_SECONDS}s)"
deadline=$((SECONDS + TIMEOUT_SECONDS))
status=""
while (( SECONDS < deadline )); do
  r=$(curl -sf "$API_URL/api/receipts/$receipt_id") || fail "get receipt failed"
  status=$(json 'd["pdf_status"]' <<<"$r")
  [[ "$status" == "done" || "$status" == "failed" ]] && break
  sleep 1
done
[[ "$status" == "done" ]] || fail "PDF status is '$status' (last_error: $(json 'd["last_error"]' <<<"$r"))"
ok "pdf_status=done after $((TIMEOUT_SECONDS - (deadline - SECONDS)))s"

step "7. Download and verify the PDF"
pdf="$OUT_DIR/receipt-summary.pdf"
curl -sf -o "$pdf" "$API_URL$(json 'd["pdf_url"]' <<<"$r")" || fail "PDF download failed"
[[ "$(head -c 5 "$pdf")" == "%PDF-" ]] || fail "downloaded file is not a PDF"
ok "PDF saved to $pdf ($(wc -c <"$pdf") bytes)"

step "8. Cross-checks"
detail=$(curl -sf "$API_URL/api/invoices/$invoice_id")
[[ "$(json 'd["receipt_count"]' <<<"$detail")" == "1" ]] && ok "invoice shows 1 receipt" || fail "receipt_count mismatch"
contains "$(fetch "$API_URL/api/invoices?limit=5")" "$invoice_id" \
  && ok "invoice appears in the list" || fail "invoice missing from list"
if [[ -n "$WORKER_URL" ]]; then
  contains "$(fetch "$WORKER_URL/metrics")" '^ledgerlite_worker_jobs_total\{result="done"\} [1-9]' \
    && ok "worker metrics count the completed job" || fail "worker done counter is 0"
fi

printf '\n\033[32mSMOKE TEST PASSED\033[0m (%d checks)\n' "$pass"
