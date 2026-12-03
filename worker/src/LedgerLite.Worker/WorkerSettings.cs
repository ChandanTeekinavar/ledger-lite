namespace LedgerLite.Worker;

/// <summary>All worker configuration, read from environment variables only (12-factor).</summary>
public sealed record WorkerSettings
{
    public string CloudProvider { get; init; } = "local";
    public string DatabaseUrl { get; init; } = "postgresql://ledgerlite:ledgerlite@127.0.0.1:5432/ledgerlite";
    public string RedisUrl { get; init; } = "redis://127.0.0.1:6379/0";

    public string StorageBucket { get; init; } = "ledgerlite-receipts";
    public string? S3EndpointUrl { get; init; }
    public string? AwsRegion { get; init; }
    public string? AzureStorageAccountUrl { get; init; }

    public string QueueName { get; init; } = "ledgerlite-jobs";
    public string? SqsQueueUrl { get; init; }
    public string? SqsDlqUrl { get; init; }
    public string? GcpProjectId { get; init; }
    public string? PubSubSubscription { get; init; }
    public string? PubSubDeadLetterTopic { get; init; }
    public string? AzureServiceBusNamespace { get; init; }

    public int MaxAttempts { get; init; } = 3;
    public int RetryBaseDelaySeconds { get; init; } = 5;
    public int Concurrency { get; init; } = 1;
    public int Port { get; init; } = 8081;
    public int ShutdownTimeoutSeconds { get; init; } = 30;
    public int HealthStaleSeconds { get; init; } = 120;
    public string? PdfFontDir { get; init; }
    public string WorkerId { get; init; } = Environment.MachineName;

    public static WorkerSettings FromEnvironment(Func<string, string?>? getEnv = null)
    {
        getEnv ??= Environment.GetEnvironmentVariable;
        string? S(string name) => string.IsNullOrWhiteSpace(getEnv(name)) ? null : getEnv(name)!.Trim();
        int I(string name, int fallback) =>
            S(name) is { } v ? (int.TryParse(v, out var n) && n > 0 ? n : throw new InvalidOperationException($"{name} must be a positive integer")) : fallback;

        var d = new WorkerSettings();
        var settings = new WorkerSettings
        {
            CloudProvider = (S("CLOUD_PROVIDER") ?? d.CloudProvider).ToLowerInvariant(),
            DatabaseUrl = S("DATABASE_URL") ?? d.DatabaseUrl,
            RedisUrl = S("REDIS_URL") ?? d.RedisUrl,
            StorageBucket = S("STORAGE_BUCKET") ?? d.StorageBucket,
            S3EndpointUrl = S("S3_ENDPOINT_URL"),
            AwsRegion = S("AWS_REGION"),
            AzureStorageAccountUrl = S("AZURE_STORAGE_ACCOUNT_URL"),
            QueueName = S("QUEUE_NAME") ?? d.QueueName,
            SqsQueueUrl = S("SQS_QUEUE_URL"),
            SqsDlqUrl = S("SQS_DLQ_URL"),
            GcpProjectId = S("GCP_PROJECT_ID"),
            PubSubSubscription = S("PUBSUB_SUBSCRIPTION"),
            PubSubDeadLetterTopic = S("PUBSUB_DEAD_LETTER_TOPIC"),
            AzureServiceBusNamespace = S("AZURE_SERVICEBUS_NAMESPACE"),
            MaxAttempts = I("MAX_ATTEMPTS", d.MaxAttempts),
            RetryBaseDelaySeconds = I("RETRY_BASE_DELAY_SECONDS", d.RetryBaseDelaySeconds),
            Concurrency = I("WORKER_CONCURRENCY", d.Concurrency),
            Port = I("WORKER_PORT", d.Port),
            ShutdownTimeoutSeconds = I("SHUTDOWN_TIMEOUT_SECONDS", d.ShutdownTimeoutSeconds),
            HealthStaleSeconds = I("HEALTH_STALE_SECONDS", d.HealthStaleSeconds),
            PdfFontDir = S("PDF_FONT_DIR"),
            WorkerId = S("WORKER_ID") ?? d.WorkerId,
        };
        settings.Validate();
        return settings;
    }

    public void Validate()
    {
        switch (CloudProvider)
        {
            case "local":
                Require(S3EndpointUrl, "S3_ENDPOINT_URL");
                break;
            case "aws":
                break;
            case "gcp":
                Require(GcpProjectId, "GCP_PROJECT_ID");
                Require(PubSubSubscription, "PUBSUB_SUBSCRIPTION");
                break;
            case "azure":
                Require(AzureStorageAccountUrl, "AZURE_STORAGE_ACCOUNT_URL");
                Require(AzureServiceBusNamespace, "AZURE_SERVICEBUS_NAMESPACE");
                break;
            default:
                throw new InvalidOperationException($"Unsupported CLOUD_PROVIDER '{CloudProvider}' (local|aws|gcp|azure)");
        }

        void Require(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{name} is required when CLOUD_PROVIDER={CloudProvider}");
        }
    }
}
