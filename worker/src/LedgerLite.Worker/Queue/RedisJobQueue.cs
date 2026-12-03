using LedgerLite.Worker.Jobs;
using StackExchange.Redis;

namespace LedgerLite.Worker.Queue;

/// <summary>
/// Local-only queue on a Valkey/Redis list (CLOUD_PROVIDER=local).
///
/// Keys (N = QUEUE_NAME):
///   N                      ready jobs (API LPUSHes, worker LMOVEs from the right = FIFO)
///   N:processing:WORKER_ID jobs this worker is handling (reliable-queue pattern)
///   N:delayed              sorted set of jobs waiting for their retry time (score = unix ms)
///   N:dlq                  dead-lettered jobs, with "last_error" set
///
/// The attempt number travels inside the message ("attempt"). In-flight jobs of a
/// crashed worker are moved back to the ready list when a worker with the same
/// WORKER_ID starts again. This is a development stand-in for SQS/PubSub/Service Bus.
/// </summary>
public sealed class RedisJobQueue : IJobQueue
{
    private const string PromoteScript = """
        local due = redis.call('ZRANGEBYSCORE', KEYS[1], '-inf', ARGV[1], 'LIMIT', 0, 100)
        for _, item in ipairs(due) do
          redis.call('ZREM', KEYS[1], item)
          redis.call('LPUSH', KEYS[2], item)
        end
        return #due
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly IDatabase _db;
    private readonly string _ready;
    private readonly string _processing;
    private readonly string _delayed;
    private readonly string _dlq;
    private readonly TimeSpan _pollInterval;
    private readonly bool _ownsConnection;

    public RedisJobQueue(IConnectionMultiplexer redis, string queueName, string consumerId,
        TimeSpan? pollInterval = null, bool ownsConnection = true)
    {
        _redis = redis;
        _db = redis.GetDatabase();
        _ready = queueName;
        _processing = $"{queueName}:processing:{consumerId}";
        _delayed = $"{queueName}:delayed";
        _dlq = $"{queueName}:dlq";
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(1);
        _ownsConnection = ownsConnection;
    }

    public string DeadLetterKey => _dlq;

    /// <summary>Moves jobs left in this consumer's processing list (after a crash) back to the ready list.</summary>
    public async Task<int> RecoverInFlightAsync()
    {
        var n = 0;
        while (await _db.ListMoveAsync(_processing, _ready, ListSide.Right, ListSide.Left) is { IsNull: false })
            n++;
        return n;
    }

    public async Task<IReadOnlyList<IQueueDelivery>> ReceiveAsync(int maxMessages, CancellationToken ct)
    {
        await _db.ScriptEvaluateAsync(PromoteScript, [_delayed, _ready],
            [DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()]);

        var items = new List<IQueueDelivery>();
        for (var i = 0; i < maxMessages; i++)
        {
            var raw = await _db.ListMoveAsync(_ready, _processing, ListSide.Right, ListSide.Left);
            if (raw.IsNull) break;
            items.Add(new Delivery(this, raw!));
        }

        if (items.Count == 0)
            await Task.Delay(_pollInterval, ct);
        return items;
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsConnection)
            await _redis.CloseAsync();
    }

    private sealed class Delivery(RedisJobQueue q, string body) : IQueueDelivery
    {
        public string Body { get; } = body;
        public JobMessage? Job { get; } = JobMessage.TryParse(body);
        public int DeliveryCount => Math.Max(1, Job?.Attempt ?? 1);

        public Task CompleteAsync(CancellationToken ct) => q._db.ListRemoveAsync(q._processing, Body, 1);

        public async Task RetryAsync(TimeSpan delay, string error, CancellationToken ct)
        {
            var next = (Job ?? new JobMessage()) with { Attempt = DeliveryCount + 1, LastError = Truncate(error) };
            var due = DateTimeOffset.UtcNow.Add(delay).ToUnixTimeMilliseconds();
            var tx = q._db.CreateTransaction();
            _ = tx.SortedSetAddAsync(q._delayed, next.ToJson(), due);
            _ = tx.ListRemoveAsync(q._processing, Body, 1);
            await tx.ExecuteAsync();
        }

        public async Task DeadLetterAsync(string reason, CancellationToken ct)
        {
            var payload = Job is null ? Body : (Job with { LastError = Truncate(reason) }).ToJson();
            var tx = q._db.CreateTransaction();
            _ = tx.ListLeftPushAsync(q._dlq, payload);
            _ = tx.ListRemoveAsync(q._processing, Body, 1);
            await tx.ExecuteAsync();
        }

        private static string Truncate(string s) => s.Length <= 500 ? s : s[..500];
    }
}
