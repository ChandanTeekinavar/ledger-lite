from sqlalchemy.exc import OperationalError


def test_healthz(client):
    r = client.get("/healthz")
    assert r.status_code == 200
    assert r.json() == {"status": "ok"}


def test_readyz_ok(client):
    r = client.get("/readyz")
    assert r.status_code == 200
    assert r.json()["database"] == "up"


def test_readyz_db_down(client, db, monkeypatch):
    def boom():
        raise OperationalError("SELECT 1", {}, Exception("connection refused"))

    monkeypatch.setattr(db, "ping", boom)
    r = client.get("/readyz")
    assert r.status_code == 503
    assert r.json()["database"] == "down"


def test_metrics_exposed(client):
    client.get("/healthz")
    r = client.get("/metrics")
    assert r.status_code == 200
    assert "ledgerlite_http_requests_total" in r.text
    assert 'route="/healthz"' in r.text


def test_request_id_echoed(client):
    r = client.get("/healthz", headers={"x-request-id": "abc123"})
    assert r.headers["x-request-id"] == "abc123"
