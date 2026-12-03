using LedgerLite.Worker.Jobs;

namespace LedgerLite.Worker.Queue;

/// <summary>One received message. Exactly one of Complete/Retry/DeadLetter must be called.</summary>
public interface IQueueDelivery
{
    string Body { get; }

    /// <summary>Null when the body is not a valid job.</summary>
    JobMessage? Job { get; }

    /// <summary>1-based number of times this message has been delivered (this delivery included).</summary>
    int DeliveryCount { get; }

    Task CompleteAsync(CancellationToken ct);
    Task RetryAsync(TimeSpan delay, string error, CancellationToken ct);
    Task DeadLetterAsync(string reason, CancellationToken ct);
}

public interface IJobQueue : IAsyncDisposable
{
    /// <summary>Waits up to a provider-specific time for messages; returns an empty list on timeout.</summary>
    Task<IReadOnlyList<IQueueDelivery>> ReceiveAsync(int maxMessages, CancellationToken ct);
}
