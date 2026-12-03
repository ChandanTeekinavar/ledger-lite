"""Job queue publisher: local (Valkey list), aws (SQS), gcp (Pub/Sub), azure (Service Bus).

The API only publishes. Retries and dead-lettering happen on the consumer side
(worker) and, in the clouds, on the queue resource itself:
  * SQS:         redrive policy (maxReceiveCount) to a DLQ
  * Pub/Sub:     subscription dead-letter policy (max delivery attempts)
  * Service Bus: queue MaxDeliveryCount, then the built-in $DeadLetterQueue
  * local:       the worker counts attempts and moves the job to "<queue>:dlq"
"""

import json
import uuid
from datetime import UTC, datetime
from typing import Protocol

from ..config import Settings


def make_job(receipt_id: uuid.UUID) -> dict:
    return {
        "job_id": str(uuid.uuid4()),
        "type": "receipt.pdf",
        "receipt_id": str(receipt_id),
        "attempt": 1,
        "enqueued_at": datetime.now(UTC).isoformat(),
    }


class JobQueue(Protocol):
    def publish(self, job: dict) -> None: ...
    def close(self) -> None: ...


class RedisListQueue:
    """Local-only queue. Producer LPUSHes, the worker LMOVEs from the right (FIFO)."""

    def __init__(self, client, name: str) -> None:
        self.client = client
        self.name = name

    def publish(self, job: dict) -> None:
        self.client.lpush(self.name, json.dumps(job))

    def close(self) -> None:
        pass


class SqsQueue:
    def __init__(self, queue_name: str, queue_url: str | None, region: str | None) -> None:
        import boto3

        self.client = boto3.client("sqs", region_name=region)
        self.url = queue_url or self.client.get_queue_url(QueueName=queue_name)["QueueUrl"]

    def publish(self, job: dict) -> None:
        self.client.send_message(QueueUrl=self.url, MessageBody=json.dumps(job))

    def close(self) -> None:
        pass


class PubSubQueue:
    def __init__(self, project: str, topic: str) -> None:
        from google.cloud import pubsub_v1

        self.publisher = pubsub_v1.PublisherClient()
        self.topic_path = self.publisher.topic_path(project, topic)

    def publish(self, job: dict) -> None:
        self.publisher.publish(self.topic_path, json.dumps(job).encode()).result(timeout=30)

    def close(self) -> None:
        self.publisher.stop()


class ServiceBusQueue:
    def __init__(self, namespace: str, queue_name: str) -> None:
        from azure.identity import DefaultAzureCredential
        from azure.servicebus import ServiceBusClient

        self.client = ServiceBusClient(fully_qualified_namespace=namespace, credential=DefaultAzureCredential())
        self.sender = self.client.get_queue_sender(queue_name=queue_name)

    def publish(self, job: dict) -> None:
        from azure.servicebus import ServiceBusMessage

        self.sender.send_messages(
            ServiceBusMessage(json.dumps(job), content_type="application/json", message_id=job["job_id"])
        )

    def close(self) -> None:
        self.sender.close()
        self.client.close()


def build_queue(settings: Settings, redis_client=None) -> JobQueue:
    match settings.cloud_provider:
        case "local":
            if redis_client is None:
                raise ValueError("a Redis client is required for the local queue")
            return RedisListQueue(redis_client, settings.queue_name)
        case "aws":
            return SqsQueue(settings.queue_name, settings.sqs_queue_url, settings.aws_region)
        case "gcp":
            if not (settings.gcp_project_id and settings.pubsub_topic):
                raise ValueError("GCP_PROJECT_ID and PUBSUB_TOPIC are required when CLOUD_PROVIDER=gcp")
            return PubSubQueue(settings.gcp_project_id, settings.pubsub_topic)
        case "azure":
            if not settings.azure_servicebus_namespace:
                raise ValueError("AZURE_SERVICEBUS_NAMESPACE is required when CLOUD_PROVIDER=azure")
            return ServiceBusQueue(settings.azure_servicebus_namespace, settings.queue_name)
    raise ValueError(f"unsupported CLOUD_PROVIDER {settings.cloud_provider!r}")
