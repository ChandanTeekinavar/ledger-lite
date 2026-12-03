"""REST endpoints."""

import hashlib
import logging
import re
import secrets
import uuid
from datetime import UTC, date, datetime
from typing import Annotated

from fastapi import APIRouter, Depends, File, HTTPException, Query, Request, Response, UploadFile, status
from fastapi.responses import JSONResponse
from prometheus_client import CONTENT_TYPE_LATEST, generate_latest
from sqlalchemy import func, select
from sqlalchemy.orm import Session

from .cache import Cache
from .config import Settings
from .metrics import INVOICES_CREATED, JOBS_PUBLISHED, RECEIPTS_UPLOADED, UPLOAD_BYTES
from .models import Invoice, Receipt
from .providers.queue import JobQueue, make_job
from .providers.storage import ObjectStorage
from .schemas import InvoiceCreate, InvoiceDetail, InvoiceList, InvoiceOut, ReceiptOut

log = logging.getLogger(__name__)

ops = APIRouter(tags=["ops"])
api = APIRouter(prefix="/api", tags=["invoices"])

CACHE_NS = "invoices"


# --- dependencies -----------------------------------------------------------

def get_session(request: Request):
    yield from request.app.state.db.session()


def get_cache(request: Request) -> Cache:
    return request.app.state.cache


def get_storage(request: Request) -> ObjectStorage:
    return request.app.state.storage


def get_queue(request: Request) -> JobQueue:
    return request.app.state.queue


def get_cfg(request: Request) -> Settings:
    return request.app.state.settings


SessionDep = Annotated[Session, Depends(get_session)]
CacheDep = Annotated[Cache, Depends(get_cache)]


# --- ops --------------------------------------------------------------------

@ops.get("/healthz", include_in_schema=False)
def healthz() -> dict:
    """Liveness: the process is up and serving HTTP. No dependency checks."""
    return {"status": "ok"}


@ops.get("/readyz", include_in_schema=False)
def readyz(request: Request) -> JSONResponse:
    """Readiness: the database is reachable."""
    try:
        request.app.state.db.ping()
    except Exception as exc:  # noqa: BLE001 - any failure means not ready
        log.warning("readiness check failed", extra={"error": str(exc)})
        return JSONResponse({"status": "unavailable", "database": "down"}, status_code=503)
    return JSONResponse({"status": "ok", "database": "up"})


@ops.get("/metrics", include_in_schema=False)
def metrics() -> Response:
    return Response(generate_latest(), media_type=CONTENT_TYPE_LATEST)


# --- helpers ----------------------------------------------------------------

def _invoice_out(inv: Invoice, receipt_count: int) -> dict:
    data = InvoiceOut.model_validate(inv).model_dump(mode="json")
    data["receipt_count"] = receipt_count
    return data


def _receipt_out(r: Receipt) -> ReceiptOut:
    out = ReceiptOut.model_validate(r)
    if r.pdf_status == "done":
        out.pdf_url = f"/api/receipts/{r.id}/pdf"
    return out


def _new_invoice_number() -> str:
    return f"INV-{datetime.now(UTC):%Y%m%d}-{secrets.token_hex(3).upper()}"


_SAFE = re.compile(r"[^A-Za-z0-9._-]+")


def _safe_filename(name: str | None) -> str:
    base = (name or "receipt").rsplit("/", 1)[-1].rsplit("\\", 1)[-1]
    cleaned = _SAFE.sub("_", base).strip("._") or "receipt"
    return cleaned[:100]


# --- invoices ---------------------------------------------------------------

@api.get("/invoices", response_model=InvoiceList)
def list_invoices(
    session: SessionDep,
    cache: CacheDep,
    limit: Annotated[int, Query(ge=1, le=100)] = 20,
    offset: Annotated[int, Query(ge=0)] = 0,
):
    version = cache.version(CACHE_NS)
    key = f"{CACHE_NS}:v{version}:list:{limit}:{offset}"
    if version >= 0 and (cached := cache.get_json(key)) is not None:
        return cached

    counts = (
        select(Receipt.invoice_id, func.count(Receipt.id).label("n")).group_by(Receipt.invoice_id).subquery()
    )
    rows = session.execute(
        select(Invoice, func.coalesce(counts.c.n, 0))
        .outerjoin(counts, counts.c.invoice_id == Invoice.id)
        .order_by(Invoice.created_at.desc(), Invoice.id)
        .limit(limit)
        .offset(offset)
    ).all()
    total = session.scalar(select(func.count(Invoice.id))) or 0
    result = {
        "items": [_invoice_out(inv, n) for inv, n in rows],
        "total": total,
        "limit": limit,
        "offset": offset,
    }
    if version >= 0:
        cache.set_json(key, result)
    return result


@api.post("/invoices", response_model=InvoiceOut, status_code=status.HTTP_201_CREATED)
def create_invoice(body: InvoiceCreate, session: SessionDep, cache: CacheDep):
    issued = body.issued_on or date.today()
    if body.due_on and body.due_on < issued:
        raise HTTPException(status_code=422, detail="due_on must not be before issued_on")
    inv = Invoice(
        number=_new_invoice_number(),
        customer_name=body.customer_name,
        customer_email=body.customer_email,
        description=body.description,
        amount=body.amount,
        currency=body.currency,
        issued_on=issued,
        due_on=body.due_on,
        status="open",
    )
    session.add(inv)
    session.commit()
    cache.bump(CACHE_NS)
    INVOICES_CREATED.inc()
    log.info("invoice created", extra={"invoice_id": str(inv.id), "number": inv.number})
    return _invoice_out(inv, 0)


@api.get("/invoices/{invoice_id}", response_model=InvoiceDetail)
def get_invoice(invoice_id: uuid.UUID, session: SessionDep, cache: CacheDep):
    version = cache.version(CACHE_NS)
    key = f"{CACHE_NS}:v{version}:one:{invoice_id}"
    invoice_data = cache.get_json(key) if version >= 0 else None
    if invoice_data is None:
        inv = session.get(Invoice, invoice_id)
        if inv is None:
            raise HTTPException(status_code=404, detail="invoice not found")
        invoice_data = InvoiceOut.model_validate(inv).model_dump(mode="json")
        if version >= 0:
            cache.set_json(key, invoice_data)
    # Receipt status changes asynchronously (worker), so receipts are never cached.
    receipts = session.scalars(
        select(Receipt).where(Receipt.invoice_id == invoice_id).order_by(Receipt.created_at)
    ).all()
    invoice_data["receipt_count"] = len(receipts)
    invoice_data["receipts"] = [_receipt_out(r).model_dump(mode="json") for r in receipts]
    return invoice_data


# --- receipts ---------------------------------------------------------------

@api.post(
    "/invoices/{invoice_id}/receipts", response_model=ReceiptOut, status_code=status.HTTP_202_ACCEPTED
)
def upload_receipt(
    invoice_id: uuid.UUID,
    file: Annotated[UploadFile, File(description="Receipt image or PDF")],
    session: SessionDep,
    cache: CacheDep,
    storage: Annotated[ObjectStorage, Depends(get_storage)],
    queue: Annotated[JobQueue, Depends(get_queue)],
    cfg: Annotated[Settings, Depends(get_cfg)],
):
    inv = session.get(Invoice, invoice_id)
    if inv is None:
        raise HTTPException(status_code=404, detail="invoice not found")

    content_type = (file.content_type or "").split(";")[0].strip().lower()
    if content_type not in cfg.allowed_content_type_set:
        raise HTTPException(
            status_code=415,
            detail=f"unsupported content type {content_type!r}; allowed: {sorted(cfg.allowed_content_type_set)}",
        )

    limit = cfg.max_upload_mb * 1024 * 1024
    data = file.file.read(limit + 1)
    if len(data) > limit:
        raise HTTPException(status_code=413, detail=f"file exceeds {cfg.max_upload_mb} MB")
    if not data:
        raise HTTPException(status_code=422, detail="file is empty")

    receipt_id = uuid.uuid4()
    filename = _safe_filename(file.filename)
    key = f"receipts/{invoice_id}/{receipt_id}/{filename}"

    storage.put(key, data, content_type)

    receipt = Receipt(
        id=receipt_id,
        invoice_id=invoice_id,
        filename=filename,
        content_type=content_type,
        size_bytes=len(data),
        sha256=hashlib.sha256(data).hexdigest(),
        object_key=key,
        pdf_status="pending",
    )
    session.add(receipt)
    session.commit()
    RECEIPTS_UPLOADED.inc()
    UPLOAD_BYTES.inc(len(data))

    job = make_job(receipt_id)
    try:
        queue.publish(job)
        JOBS_PUBLISHED.labels("ok").inc()
    except Exception as exc:
        JOBS_PUBLISHED.labels("error").inc()
        receipt.pdf_status = "failed"
        receipt.last_error = f"enqueue failed: {exc}"
        session.commit()
        log.exception("failed to publish job", extra={"receipt_id": str(receipt_id)})
        raise HTTPException(status_code=503, detail="receipt stored but job could not be queued") from exc

    cache.bump(CACHE_NS)
    log.info(
        "receipt uploaded",
        extra={"receipt_id": str(receipt_id), "invoice_id": str(invoice_id), "job_id": job["job_id"],
               "size_bytes": len(data)},
    )
    return _receipt_out(receipt)


@api.get("/receipts/{receipt_id}", response_model=ReceiptOut)
def get_receipt(receipt_id: uuid.UUID, session: SessionDep):
    r = session.get(Receipt, receipt_id)
    if r is None:
        raise HTTPException(status_code=404, detail="receipt not found")
    return _receipt_out(r)


@api.get("/receipts/{receipt_id}/pdf")
def download_pdf(
    receipt_id: uuid.UUID,
    session: SessionDep,
    storage: Annotated[ObjectStorage, Depends(get_storage)],
):
    r = session.get(Receipt, receipt_id)
    if r is None:
        raise HTTPException(status_code=404, detail="receipt not found")
    if r.pdf_status != "done" or not r.pdf_key:
        raise HTTPException(status_code=409, detail=f"PDF not ready (status: {r.pdf_status})")
    data = storage.get(r.pdf_key)
    stem = r.filename.rsplit(".", 1)[0]
    return Response(
        data,
        media_type="application/pdf",
        headers={"Content-Disposition": f'attachment; filename="{stem}-summary.pdf"'},
    )
