namespace LedgerLite.Worker.Jobs;

public enum FailureAction { Retry, DeadLetter }

public sealed record FailureDecision(FailureAction Action, TimeSpan Delay);

/// <summary>Decides what happens to a failed job: retry with exponential backoff, or dead-letter.</summary>
public sealed class RetryPolicy(int maxAttempts, TimeSpan baseDelay, TimeSpan? maxDelay = null)
{
    private readonly TimeSpan _maxDelay = maxDelay ?? TimeSpan.FromMinutes(5);

    public int MaxAttempts => maxAttempts;

    /// <param name="deliveryCount">1-based count of deliveries so far, including the one that just failed.</param>
    /// <param name="permanent">True for errors that a retry cannot fix (bad message, missing receipt).</param>
    public FailureDecision Decide(int deliveryCount, bool permanent)
    {
        if (permanent || deliveryCount >= maxAttempts)
            return new FailureDecision(FailureAction.DeadLetter, TimeSpan.Zero);

        var exponent = Math.Max(0, deliveryCount - 1);
        var delay = TimeSpan.FromSeconds(baseDelay.TotalSeconds * Math.Pow(2, exponent));
        return new FailureDecision(FailureAction.Retry, delay > _maxDelay ? _maxDelay : delay);
    }
}

/// <summary>An error that will not go away on retry.</summary>
public sealed class PermanentJobException(string message) : Exception(message);
