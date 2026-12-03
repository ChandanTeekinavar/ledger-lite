"""Write-only object storage for the report job.

Same providers and the same default-credential-chain rule as the API:
local = MinIO via S3 API, aws = S3, gcp = GCS, azure = Blob. No keys in code.
"""

from collections.abc import Mapping


class S3Writer:
    def __init__(self, bucket: str, endpoint_url: str | None, region: str | None) -> None:
        import boto3
        from botocore.config import Config

        self.bucket = bucket
        self.client = boto3.client(
            "s3",
            endpoint_url=endpoint_url,
            region_name=region,
            config=Config(s3={"addressing_style": "path" if endpoint_url else "auto"}, retries={"mode": "standard"}),
        )

    def put(self, key: str, data: bytes, content_type: str) -> None:
        self.client.put_object(Bucket=self.bucket, Key=key, Body=data, ContentType=content_type)


class GcsWriter:
    def __init__(self, bucket: str, project: str | None) -> None:
        from google.cloud import storage

        self.bucket = storage.Client(project=project).bucket(bucket)

    def put(self, key: str, data: bytes, content_type: str) -> None:
        self.bucket.blob(key).upload_from_string(data, content_type=content_type)


class AzureBlobWriter:
    def __init__(self, account_url: str, container: str) -> None:
        from azure.identity import DefaultAzureCredential
        from azure.storage.blob import BlobServiceClient

        self.container = BlobServiceClient(account_url, credential=DefaultAzureCredential()).get_container_client(container)

    def put(self, key: str, data: bytes, content_type: str) -> None:
        from azure.storage.blob import ContentSettings

        self.container.upload_blob(key, data, overwrite=True, content_settings=ContentSettings(content_type=content_type))


def build_storage(env: Mapping[str, str]):
    provider = env.get("CLOUD_PROVIDER", "local").lower()
    bucket = env.get("STORAGE_BUCKET", "ledgerlite-receipts")
    match provider:
        case "local":
            endpoint = env.get("S3_ENDPOINT_URL")
            if not endpoint:
                raise ValueError("S3_ENDPOINT_URL is required when CLOUD_PROVIDER=local")
            return S3Writer(bucket, endpoint, env.get("AWS_REGION", "us-east-1"))
        case "aws":
            return S3Writer(bucket, None, env.get("AWS_REGION"))
        case "gcp":
            return GcsWriter(bucket, env.get("GCP_PROJECT_ID"))
        case "azure":
            url = env.get("AZURE_STORAGE_ACCOUNT_URL")
            if not url:
                raise ValueError("AZURE_STORAGE_ACCOUNT_URL is required when CLOUD_PROVIDER=azure")
            return AzureBlobWriter(url, bucket)
    raise ValueError(f"unsupported CLOUD_PROVIDER {provider!r}")
