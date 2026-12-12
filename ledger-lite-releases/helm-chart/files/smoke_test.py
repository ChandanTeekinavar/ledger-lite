"""End-to-end check used by `helm test`: web -> api -> database/queue/storage -> worker -> PDF."""
import json, os, struct, sys, time, urllib.request, uuid, zlib

BASE = os.environ["BASE_URL"]


def call(path, data=None, headers=None):
    req = urllib.request.Request(BASE + path, data=data, headers=headers or {})
    with urllib.request.urlopen(req, timeout=30) as res:
        return res.status, res.read()


def retry(what, fn, seconds=180):
    end = time.time() + seconds
    while True:
        try:
            result = fn()
            if result:
                print("PASS", what)
                return result
        except Exception as exc:  # services may still be starting
            last = exc
        else:
            last = "condition not met"
        if time.time() > end:
            sys.exit(f"FAIL {what}: {last}")
        time.sleep(3)


def png():
    chunk = lambda t, d: struct.pack(">I", len(d)) + t + d + struct.pack(">I", zlib.crc32(t + d))
    raw = b"".join(b"\x00" + bytes(64 * 3) for _ in range(64))
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", 64, 64, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(raw)) + chunk(b"IEND", b""))


retry("web serves the UI", lambda: b"<title>LedgerLite</title>" in call("/")[1])
retry("api answers through web", lambda: call("/api/invoices")[0] == 200)
body = json.dumps({"customer_name": "helm test", "amount": "1.00", "currency": "INR"}).encode()
invoice = json.loads(call("/api/invoices", body, {"Content-Type": "application/json"})[1])
print("PASS invoice created", invoice["id"])

boundary = uuid.uuid4().hex
upload = (f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="test.png"\r\n'
          f"Content-Type: image/png\r\n\r\n").encode() + png() + f"\r\n--{boundary}--\r\n".encode()
receipt = retry("receipt uploaded", lambda: json.loads(call(
    f"/api/invoices/{invoice['id']}/receipts", upload,
    {"Content-Type": f"multipart/form-data; boundary={boundary}"})[1]))


def done():
    status = json.loads(call(f"/api/receipts/{receipt['id']}")[1])
    if status["pdf_status"] == "failed":
        sys.exit(f"FAIL worker: {status.get('last_error')}")
    return status["pdf_status"] == "done"


retry("worker generated the PDF", done)
retry("PDF downloads", lambda: call(f"/api/receipts/{receipt['id']}/pdf")[1].startswith(b"%PDF-"))
print("LedgerLite is working.")
