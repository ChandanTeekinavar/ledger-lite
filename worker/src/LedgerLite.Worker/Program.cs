using System.Text.Json;
using LedgerLite.Worker;
using LedgerLite.Worker.Data;
using LedgerLite.Worker.Jobs;
using LedgerLite.Worker.Pdf;
using LedgerLite.Worker.Queue;
using LedgerLite.Worker.Storage;
using Npgsql;
using Prometheus;
using StackExchange.Redis;

var settings = WorkerSettings.FromEnvironment();

var builder = WebApplication.CreateSlimBuilder(args);

// Structured JSON logs to stdout.
builder.Logging.ClearProviders();
builder.Logging.AddJsonConsole(o =>
{
    o.IncludeScopes = true;
    o.UseUtcTimestamp = true;
    o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
    o.JsonWriterOptions = new JsonWriterOptions { Indented = false };
});
builder.Logging.SetMinimumLevel(Enum.TryParse<LogLevel>(Environment.GetEnvironmentVariable("LOG_LEVEL"), true, out var lvl) ? lvl : LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

builder.WebHost.UseUrls($"http://0.0.0.0:{settings.Port}");
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(settings.ShutdownTimeoutSeconds));

builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<Heartbeat>();
builder.Services.AddSingleton(new RetryPolicy(settings.MaxAttempts, TimeSpan.FromSeconds(settings.RetryBaseDelaySeconds)));
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(ConnectionStrings.ToNpgsql(settings.DatabaseUrl)));
builder.Services.AddSingleton<IReceiptRepository, ReceiptRepository>();
builder.Services.AddSingleton<ReceiptProcessor>();

builder.Services.AddSingleton<IObjectStorage>(_ => settings.CloudProvider switch
{
    "local" => new S3ObjectStorage(settings.StorageBucket, settings.S3EndpointUrl, settings.AwsRegion),
    "aws" => new S3ObjectStorage(settings.StorageBucket, null, settings.AwsRegion),
    "gcp" => GcsObjectStorage.CreateAsync(settings.StorageBucket).GetAwaiter().GetResult(),
    "azure" => new AzureBlobObjectStorage(settings.AzureStorageAccountUrl!, settings.StorageBucket),
    _ => throw new InvalidOperationException(settings.CloudProvider),
});

builder.Services.AddSingleton<IJobQueue>(_ => settings.CloudProvider switch
{
    "local" => new RedisJobQueue(
        ConnectionMultiplexer.Connect(ConnectionStrings.ToStackExchangeRedis(settings.RedisUrl)),
        settings.QueueName, settings.WorkerId),
    "aws" => SqsJobQueue.CreateAsync(settings).GetAwaiter().GetResult(),
    "gcp" => PubSubJobQueue.CreateAsync(settings).GetAwaiter().GetResult(),
    "azure" => new ServiceBusJobQueue(settings),
    _ => throw new InvalidOperationException(settings.CloudProvider),
});

builder.Services.AddHostedService<JobConsumer>();

var app = builder.Build();
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("LedgerLite.Worker");

WorkerMetrics.Initialise();
var fontFile = ReceiptPdfBuilder.Initialise(settings.PdfFontDir);
log.LogInformation("Worker starting: provider={Provider} port={Port} font={Font}", settings.CloudProvider, settings.Port, fontFile);

// Liveness: the consumer loop has ticked recently.
app.MapGet("/healthz", (Heartbeat hb) =>
{
    var age = hb.Age.TotalSeconds;
    return age <= settings.HealthStaleSeconds
        ? Results.Ok(new { status = "ok", heartbeat_age_seconds = Math.Round(age, 1) })
        : Results.Json(new { status = "stale", heartbeat_age_seconds = Math.Round(age, 1) }, statusCode: 503);
});
app.MapMetrics("/metrics");

app.Run();
