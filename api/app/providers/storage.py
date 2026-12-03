"""Object storage abstraction: local (MinIO / S3 API), aws (S3), gcp (GCS), azure (Blob).

Every cloud client uses its SDK's default credential chain. No keys are read
or passed in code:
  * aws/local: boto3 chain (env vars for local MinIO, EKS Pod Identity / IRSA in AWS)
  * gcp:       Application Default Credentials (GKE Workload Identity)
  * azure:     DefaultAzureCredential (AKS Workload Identity)
"""

from typing import Protocol

from ..config import Settings


class ObjectStorage(Protocol):
    def put(self, key: str, data: bytes, content_type: str) -> None: ...
    def get(self, key: str) -> bytes: ...
    def check(self) -> None: ...


class S3Storage:
    def __init__(self, bucket: str, endpoint_url: str | None = None, region: str | None = None) -> None:
        import boto3
        from botocore.config import Config

        cfg = Config(
            retries={"max_attempts": 5, "mode": "standard"},
            s3={"addressing_style": "path" if endpoint_url else "auto"},
        )
        self.bucket = bucket
        self.client = boto3.client("s3", endpoint_url=endpoint_url, region_name=region, config=cfg)

    def put(self, key: str, data: bytes, content_type: str) -> None:
        self.client.put_object(Bucket=self.bucket, Key=key, Body=data, ContentType=content_type)

    def get(self, key: str) -> bytes:
        return self.client.get_object(Bucket=self.bucket, Key=key)["Body"].read()

    def check(self) -> None:
        self.client.head_bucket(Bucket=self.bucket)


class GcsStorage:
    def __init__(self, bucket: str, project: str | None = None) -> None:
        from google.cloud import storage

        self.client = storage.Client(project=project)
        self.bucket = self.client.bucket(bucket)

    def put(self, key: str, data: bytes, content_type: str) -> None:
        self.bucket.blob(key).upload_from_string(data, content_type=content_type)

    def get(self, key: str) -> bytes:
        return self.bucket.blob(key).download_as_bytes()

    def check(self) -> None:
        self.bucket.reload()


class AzureBlobStorage:
    def __init__(self, account_url: str, container: str) -> None:
        from azure.identity import DefaultAzureCredential
        from azure.storage.blob import BlobServiceClient

        service = BlobServiceClient(account_url=account_url, credential=DefaultAzureCredential())
        self.container = service.get_container_client(container)

    def put(self, key: str, data: bytes, content_type: str) -> None:
        from azure.storage.blob import ContentSettings

        self.container.upload_blob(
            key, data, overwrite=True, content_settings=ContentSettings(content_type=content_type)
        )

    def get(self, key: str) -> bytes:
        return self.container.download_blob(key).readall()

    def check(self) -> None:
        self.container.get_container_properties()


def build_storage(settings: Settings) -> ObjectStorage:
    match settings.cloud_provider:
        case "local":
            if not settings.s3_endpoint_url:
                raise ValueError("S3_ENDPOINT_URL is required when CLOUD_PROVIDER=local")
            return S3Storage(settings.storage_bucket, settings.s3_endpoint_url, settings.aws_region or "us-east-1")
        case "aws":
            return S3Storage(settings.storage_bucket, None, settings.aws_region)
        case "gcp":
            return GcsStorage(settings.storage_bucket, settings.gcp_project_id)
        case "azure":
            if not settings.azure_storage_account_url:
                raise ValueError("AZURE_STORAGE_ACCOUNT_URL is required when CLOUD_PROVIDER=azure")
            return AzureBlobStorage(settings.azure_storage_account_url, settings.storage_bucket)
    raise ValueError(f"unsupported CLOUD_PROVIDER {settings.cloud_provider!r}")
