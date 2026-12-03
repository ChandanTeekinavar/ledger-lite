PNG_1PX = bytes.fromhex(
    "89504e470d0a1a0a0000000d4948445200000001000000010806000000"
    "1f15c4890000000d49444154789c6360f8cf00000301010018dd8db00000000049454e44ae426082"
)


def create(client, **overrides):
    body = {"customer_name": "Acme Traders", "amount": "1499.50", "currency": "INR"} | overrides
    r = client.post("/api/invoices", json=body)
    assert r.status_code == 201, r.text
    return r.json()


def test_create_and_get_invoice(client):
    inv = create(client, customer_email="ap@acme.example")
    assert inv["number"].startswith("INV-")
    assert inv["amount"] == "1499.50"
    assert inv["status"] == "open"

    r = client.get(f"/api/invoices/{inv['id']}")
    assert r.status_code == 200
    assert r.json()["customer_name"] == "Acme Traders"
    assert r.json()["receipts"] == []


def test_create_validation(client):
    assert client.post("/api/invoices", json={"customer_name": "x", "amount": "-1"}).status_code == 422
    assert client.post("/api/invoices", json={"customer_name": "x", "amount": "1", "currency": "inr"}).status_code == 422
    r = client.post(
        "/api/invoices",
        json={"customer_name": "x", "amount": "1", "issued_on": "2026-02-01", "due_on": "2026-01-01"},
    )
    assert r.status_code == 422


def test_list_invoices_paginates_and_counts(client):
    for i in range(3):
        create(client, customer_name=f"Customer {i}")
    r = client.get("/api/invoices", params={"limit": 2})
    body = r.json()
    assert body["total"] == 3
    assert len(body["items"]) == 2
    assert all(item["receipt_count"] == 0 for item in body["items"])


def test_list_is_cached_and_invalidated(client, cache):
    create(client)
    client.get("/api/invoices")
    assert any(":list:" in k for k in cache.data)
    before = cache.versions["invoices"]
    create(client, customer_name="Second")
    assert cache.versions["invoices"] == before + 1
    assert client.get("/api/invoices").json()["total"] == 2


def test_get_unknown_invoice(client):
    r = client.get("/api/invoices/00000000-0000-0000-0000-000000000000")
    assert r.status_code == 404


def test_upload_receipt_stores_object_and_publishes_job(client, storage, queue):
    inv = create(client)
    r = client.post(
        f"/api/invoices/{inv['id']}/receipts",
        files={"file": ("my receipt.png", PNG_1PX, "image/png")},
    )
    assert r.status_code == 202, r.text
    rec = r.json()
    assert rec["pdf_status"] == "pending"
    assert rec["filename"] == "my_receipt.png"
    assert rec["pdf_url"] is None

    key = f"receipts/{inv['id']}/{rec['id']}/my_receipt.png"
    assert storage.objects[key] == (PNG_1PX, "image/png")
    assert len(queue.jobs) == 1
    assert queue.jobs[0]["receipt_id"] == rec["id"]
    assert queue.jobs[0]["attempt"] == 1

    detail = client.get(f"/api/invoices/{inv['id']}").json()
    assert detail["receipt_count"] == 1


def test_upload_rejects_bad_type_and_size(client):
    inv = create(client)
    url = f"/api/invoices/{inv['id']}/receipts"
    assert client.post(url, files={"file": ("a.txt", b"hi", "text/plain")}).status_code == 415
    big = b"0" * (1024 * 1024 + 1)  # max_upload_mb=1 in the test settings
    assert client.post(url, files={"file": ("a.png", big, "image/png")}).status_code == 413
    assert client.post(url, files={"file": ("a.png", b"", "image/png")}).status_code == 422


def test_upload_marks_failed_when_queue_down(client, queue, db):
    from app.models import Receipt

    queue.fail = True
    inv = create(client)
    r = client.post(f"/api/invoices/{inv['id']}/receipts", files={"file": ("a.png", PNG_1PX, "image/png")})
    assert r.status_code == 503
    with db.sessionmaker() as s:
        rec = s.query(Receipt).one()
        assert rec.pdf_status == "failed"
        assert "enqueue failed" in rec.last_error


def test_pdf_download_flow(client, storage, db):
    from app.models import Receipt

    inv = create(client)
    rec = client.post(
        f"/api/invoices/{inv['id']}/receipts", files={"file": ("r.png", PNG_1PX, "image/png")}
    ).json()

    assert client.get(f"/api/receipts/{rec['id']}/pdf").status_code == 409

    # Simulate the worker finishing the job.
    pdf_key = f"pdfs/{inv['id']}/{rec['id']}.pdf"
    storage.put(pdf_key, b"%PDF-1.7 fake", "application/pdf")
    with db.sessionmaker() as s:
        row = s.get(Receipt, __import__("uuid").UUID(rec["id"]))
        row.pdf_status, row.pdf_key = "done", pdf_key
        s.commit()

    status = client.get(f"/api/receipts/{rec['id']}").json()
    assert status["pdf_url"] == f"/api/receipts/{rec['id']}/pdf"
    r = client.get(status["pdf_url"])
    assert r.status_code == 200
    assert r.headers["content-type"] == "application/pdf"
    assert r.content.startswith(b"%PDF")
