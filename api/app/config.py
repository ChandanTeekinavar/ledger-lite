"""Application settings, read only from environment variables (12-factor)."""

from functools import lru_cache
from typing import Literal

from pydantic import Field
from pydantic_settings import BaseSettings, SettingsConfigDict

CloudProvider = Literal["local", "aws", "gcp", "azure"]


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=None, extra="ignore", case_sensitive=False)

    # General
    app_env: str = "development"
    log_level: str = "INFO"
    cloud_provider: CloudProvider = "local"

    # PostgreSQL (SQLAlchemy URL, e.g. postgresql+psycopg://user:pass@host:5432/db)
    database_url: str = "postgresql+psycopg://ledgerlite:ledgerlite@127.0.0.1:5432/ledgerlite"
    db_pool_size: int = 5
    db_max_overflow: int = 5

    # Valkey / Redis (cache, and the queue when CLOUD_PROVIDER=local)
    redis_url: str = "redis://127.0.0.1:6379/0"
    cache_ttl_seconds: int = 60

    # Object storage: bucket (S3/GCS) or container (Azure Blob)
    storage_bucket: str = "ledgerlite-receipts"
    s3_endpoint_url: str | None = None  # only for local MinIO / S3-compatible stores
    aws_region: str | None = None
    azure_storage_account_url: str | None = None  # https://<account>.blob.core.windows.net

    # Queue
    queue_name: str = "ledgerlite-jobs"  # local list name / SQS queue name / Service Bus queue name
    sqs_queue_url: str | None = None  # optional, skips the GetQueueUrl lookup
    gcp_project_id: str | None = None
    pubsub_topic: str | None = None
    azure_servicebus_namespace: str | None = None  # <ns>.servicebus.windows.net

    # HTTP
    max_upload_mb: int = 10
    cors_origins: str = ""  # comma-separated; empty = CORS disabled

    allowed_content_types: str = Field(default="image/png,image/jpeg,application/pdf")

    @property
    def cors_origin_list(self) -> list[str]:
        return [o.strip() for o in self.cors_origins.split(",") if o.strip()]

    @property
    def allowed_content_type_set(self) -> set[str]:
        return {c.strip() for c in self.allowed_content_types.split(",") if c.strip()}


@lru_cache
def get_settings() -> Settings:
    return Settings()
