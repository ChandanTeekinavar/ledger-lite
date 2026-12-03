using Amazon.SQS;
using Amazon.SQS.Model;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Google.Api.Gax.Grpc;
using Google.Cloud.PubSub.V1;
using Google.Protobuf;
using Grpc.Core;
using LedgerLite.Worker.Jobs;

namespace LedgerLite.Worker.Queue;

/// <summary>
/// AWS SQS. Identity: default AWS credential chain (EKS Pod Identity / IRSA).
/// Retries: the message is left on the queue with a visibility timeout equal to the backoff.
/// Dead letter: sent to SQS_DLQ_URL if set; otherwise made visible again so the queue's
/// redrive policy (maxReceiveCount = MAX_ATTEMPTS) moves it to the DLQ.
/// </summary>
public sealed class SqsJobQueue : IJobQueue
{
    private readonly IAmazonSQS _sqs;
    private readonly string _queueUrl;
    private readonly string? _dlqUrl;

    private SqsJobQueue(IAmazonSQS sqs, string queueUrl, string? dlqUrl)
    {
        _sqs = sqs;
        _queueUrl = queueUrl;
        _dlqUrl = dlqUrl;
    }

    public static async Task<SqsJobQueue> CreateAsync(WorkerSettings s)
    {
        var sqs = new AmazonSQSClient(); // region + credentials from the default chain
        var url = s.SqsQueueUrl ?? (await sqs.GetQueueUrlAsync(s.QueueName)).QueueUrl;
        return new SqsJobQueue(sqs, url, s.SqsDlqUrl);
    }

    public async Task<IReadOnlyList<IQueueDelivery>> ReceiveAsync(int maxMessages, CancellationToken ct)
    {
        var resp = await _sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = _queueUrl,
            MaxNumberOfMessages = Math.Clamp(maxMessages, 1, 10),
            WaitTimeSeconds = 20,
            MessageSystemAttributeNames = ["ApproximateReceiveCount"],
        }, ct);
        return (resp.Messages ?? []).Select(m => (IQueueDelivery)new Delivery(this, m)).ToList();
    }

    public ValueTask DisposeAsync()
    {
        _sqs.Dispose();
        return ValueTask.CompletedTask;
    }

    private sealed class Delivery(SqsJobQueue q, Message m) : IQueueDelivery
    {
        public string Body => m.Body;
        public JobMessage? Job { get; } = JobMessage.TryParse(m.Body);
        public int DeliveryCount =>
            m.Attributes != null && m.Attributes.TryGetValue("ApproximateReceiveCount", out var v) && int.TryParse(v, out var n) ? n : 1;

        public Task CompleteAsync(CancellationToken ct) => q._sqs.DeleteMessageAsync(q._queueUrl, m.ReceiptHandle, ct);

        public Task RetryAsync(TimeSpan delay, string error, CancellationToken ct) =>
            q._sqs.ChangeMessageVisibilityAsync(q._queueUrl, m.ReceiptHandle, (int)Math.Min(delay.TotalSeconds, 43200), ct);

        public async Task DeadLetterAsync(string reason, CancellationToken ct)
        {
            if (q._dlqUrl is null)
            {
                await q._sqs.ChangeMessageVisibilityAsync(q._queueUrl, m.ReceiptHandle, 0, ct);
                return;
            }
            await q._sqs.SendMessageAsync(new SendMessageRequest
            {
                QueueUrl = q._dlqUrl,
                MessageBody = m.Body,
                MessageAttributes = new Dictionary<string, MessageAttributeValue>
                {
                    ["last_error"] = new() { DataType = "String", StringValue = reason.Length > 250 ? reason[..250] : reason },
                },
            }, ct);
            await q._sqs.DeleteMessageAsync(q._queueUrl, m.ReceiptHandle, ct);
        }
    }
}

/// <summary>
/// GCP Pub/Sub (pull). Identity: Application Default Credentials (GKE Workload Identity).
/// DeliveryCount comes from the subscription's dead-letter policy; without that policy Pub/Sub
/// reports 0 and the worker can never count attempts, so configure it.
/// Retries: ack deadline set to the backoff (nack with delay).
/// Dead letter: published to PUBSUB_DEAD_LETTER_TOPIC if set, else nacked so the subscription's
/// dead-letter policy moves it after max delivery attempts.
/// </summary>
public sealed class PubSubJobQueue : IJobQueue
{
    private readonly SubscriberServiceApiClient _subscriber;
    private readonly PublisherServiceApiClient? _publisher;
    private readonly SubscriptionName _subscription;
    private readonly TopicName? _deadLetterTopic;

    private PubSubJobQueue(SubscriberServiceApiClient subscriber, PublisherServiceApiClient? publisher,
        SubscriptionName subscription, TopicName? deadLetterTopic)
    {
        _subscriber = subscriber;
        _publisher = publisher;
        _subscription = subscription;
        _deadLetterTopic = deadLetterTopic;
    }

    public static async Task<PubSubJobQueue> CreateAsync(WorkerSettings s)
    {
        var subscriber = await SubscriberServiceApiClient.CreateAsync();
        PublisherServiceApiClient? publisher = null;
        TopicName? dlt = null;
        if (s.PubSubDeadLetterTopic is { } topic)
        {
            publisher = await PublisherServiceApiClient.CreateAsync();
            dlt = TopicName.FromProjectTopic(s.GcpProjectId!, topic);
        }
        return new PubSubJobQueue(subscriber, publisher,
            SubscriptionName.FromProjectSubscription(s.GcpProjectId!, s.PubSubSubscription!), dlt);
    }

    public async Task<IReadOnlyList<IQueueDelivery>> ReceiveAsync(int maxMessages, CancellationToken ct)
    {
        try
        {
            var resp = await _subscriber.PullAsync(
                new PullRequest { SubscriptionAsSubscriptionName = _subscription, MaxMessages = Math.Clamp(maxMessages, 1, 100) },
                CallSettings.FromCancellationToken(ct).WithTimeout(TimeSpan.FromSeconds(30)));
            return resp.ReceivedMessages.Select(m => (IQueueDelivery)new Delivery(this, m)).ToList();
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.DeadlineExceeded)
        {
            return [];
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Delivery(PubSubJobQueue q, ReceivedMessage m) : IQueueDelivery
    {
        public string Body { get; } = m.Message.Data.ToStringUtf8();
        public JobMessage? Job => JobMessage.TryParse(Body);
        public int DeliveryCount => Math.Max(1, m.DeliveryAttempt);

        public Task CompleteAsync(CancellationToken ct) =>
            q._subscriber.AcknowledgeAsync(q._subscription, [m.AckId], ct);

        public Task RetryAsync(TimeSpan delay, string error, CancellationToken ct) =>
            q._subscriber.ModifyAckDeadlineAsync(q._subscription, [m.AckId], (int)Math.Min(delay.TotalSeconds, 600), ct);

        public async Task DeadLetterAsync(string reason, CancellationToken ct)
        {
            if (q._publisher is null || q._deadLetterTopic is null)
            {
                await q._subscriber.ModifyAckDeadlineAsync(q._subscription, [m.AckId], 0, ct);
                return;
            }
            var msg = new PubsubMessage { Data = ByteString.CopyFromUtf8(Body) };
            msg.Attributes["last_error"] = reason.Length > 250 ? reason[..250] : reason;
            await q._publisher.PublishAsync(q._deadLetterTopic, [msg], ct);
            await q._subscriber.AcknowledgeAsync(q._subscription, [m.AckId], ct);
        }
    }
}

/// <summary>
/// Azure Service Bus queue. Identity: DefaultAzureCredential (AKS Workload Identity); the
/// namespace FQDN is used, never a connection string.
/// Retries: abandon (redelivered at once; Service Bus has no per-message delay on abandon).
/// Dead letter: explicit DeadLetterMessageAsync, and the queue's MaxDeliveryCount as a backstop.
/// </summary>
public sealed class ServiceBusJobQueue : IJobQueue
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusReceiver _receiver;

    public ServiceBusJobQueue(WorkerSettings s)
    {
        _client = new ServiceBusClient(s.AzureServiceBusNamespace, new DefaultAzureCredential());
        _receiver = _client.CreateReceiver(s.QueueName, new ServiceBusReceiverOptions { ReceiveMode = ServiceBusReceiveMode.PeekLock });
    }

    public async Task<IReadOnlyList<IQueueDelivery>> ReceiveAsync(int maxMessages, CancellationToken ct)
    {
        var msgs = await _receiver.ReceiveMessagesAsync(Math.Max(1, maxMessages), TimeSpan.FromSeconds(20), ct);
        return msgs.Select(m => (IQueueDelivery)new Delivery(this, m)).ToList();
    }

    public async ValueTask DisposeAsync()
    {
        await _receiver.DisposeAsync();
        await _client.DisposeAsync();
    }

    private sealed class Delivery(ServiceBusJobQueue q, ServiceBusReceivedMessage m) : IQueueDelivery
    {
        public string Body { get; } = m.Body.ToString();
        public JobMessage? Job => JobMessage.TryParse(Body);
        public int DeliveryCount => Math.Max(1, m.DeliveryCount);

        public Task CompleteAsync(CancellationToken ct) => q._receiver.CompleteMessageAsync(m, ct);

        public Task RetryAsync(TimeSpan delay, string error, CancellationToken ct) =>
            q._receiver.AbandonMessageAsync(m, cancellationToken: ct);

        public Task DeadLetterAsync(string reason, CancellationToken ct) =>
            q._receiver.DeadLetterMessageAsync(m, "ProcessingFailed", reason.Length > 1000 ? reason[..1000] : reason, ct);
    }
}
