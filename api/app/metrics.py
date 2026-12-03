"""Prometheus metrics.

Run one uvicorn process per container (scale with replicas); the default
prometheus_client registry is per-process.
"""

from prometheus_client import Counter, Histogram

HTTP_REQUESTS = Counter(
    "ledgerlite_http_requests_total", "HTTP requests handled", ["method", "route", "status"]
)
HTTP_LATENCY = Histogram(
    "ledgerlite_http_request_duration_seconds",
    "HTTP request latency",
    ["method", "route"],
    buckets=(0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10),
)
INVOICES_CREATED = Counter("ledgerlite_invoices_created_total", "Invoices created")
RECEIPTS_UPLOADED = Counter("ledgerlite_receipts_uploaded_total", "Receipts uploaded")
UPLOAD_BYTES = Counter("ledgerlite_receipt_upload_bytes_total", "Bytes of receipts uploaded")
JOBS_PUBLISHED = Counter("ledgerlite_jobs_published_total", "Jobs published to the queue", ["result"])
CACHE_EVENTS = Counter("ledgerlite_cache_events_total", "Cache lookups", ["result"])
