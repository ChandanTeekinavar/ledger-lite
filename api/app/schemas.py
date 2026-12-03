"""Request/response models."""

import uuid
from datetime import date, datetime
from decimal import Decimal
from typing import Annotated

from pydantic import BaseModel, ConfigDict, EmailStr, Field, StringConstraints

Currency = Annotated[str, StringConstraints(pattern=r"^[A-Z]{3}$")]


class InvoiceCreate(BaseModel):
    customer_name: Annotated[str, StringConstraints(strip_whitespace=True, min_length=1, max_length=200)]
    customer_email: EmailStr | None = None
    description: Annotated[str, StringConstraints(max_length=2000)] | None = None
    amount: Annotated[Decimal, Field(gt=0, max_digits=12, decimal_places=2)]
    currency: Currency = "INR"
    issued_on: date | None = None
    due_on: date | None = None


class ReceiptOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: uuid.UUID
    invoice_id: uuid.UUID
    filename: str
    content_type: str
    size_bytes: int
    sha256: str
    pdf_status: str
    attempts: int
    last_error: str | None
    created_at: datetime
    processed_at: datetime | None
    pdf_url: str | None = None


class InvoiceOut(BaseModel):
    model_config = ConfigDict(from_attributes=True)

    id: uuid.UUID
    number: str
    customer_name: str
    customer_email: str | None
    description: str | None
    amount: Decimal
    currency: str
    status: str
    issued_on: date
    due_on: date | None
    created_at: datetime
    receipt_count: int = 0


class InvoiceDetail(InvoiceOut):
    receipts: list[ReceiptOut] = []


class InvoiceList(BaseModel):
    items: list[InvoiceOut]
    total: int
    limit: int
    offset: int
