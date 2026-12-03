using LedgerLite.Worker.Queue;

namespace LedgerLite.Worker;

/// <summary>Liveness heartbeat: each consumer loop ticks it; /healthz fails if it goes stale.</summary>
public sealed class Heartbeat(TimeProvider clock)
{
    private long _lastTicks = clock.GetUtcNow().UtcTicks;

    public void Beat() => Interlocked.Exchange(ref _lastTicks, clock.GetUtcNow().UtcTicks);

    public TimeSpan Age => clock.GetUtcNow() - new DateTimeOffset(Interlocked.Read(ref _lastTicks), TimeSpan.Zero);
}

/// <summary>
/// Runs WORKER_CONCURRENCY receive loops. On SIGTERM the host cancels <c>stoppingToken</c>:
/// receiving stops immediately, but a job already in progress is allowed to finish (it gets
/// a token that only fires when SHUTDOWN_TIMEOUT_SECONDS is about to run out).
/// </summary>
public sealed class JobConsumer(
    IJobQueue queue,
    ReceiptProcessor processor,
    Heartbeat heartbeat,
    WorkerSettings settings,
    ILogger<JobConsumer> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (queue is RedisJobQueue local)
        {
            var recovered = await local.RecoverInFlightAsync();
            if (recovered > 0) log.LogWarning("Recovered {Count} in-flight job(s) from a previous run", recovered);
        }

        log.LogInformation("Consumer started: provider={Provider} concurrency={Concurrency} maxAttempts={MaxAttempts}",
            settings.CloudProvider, settings.Concurrency, settings.MaxAttempts);

        // Hard deadline for in-flight work, a little shorter than the host shutdown timeout.
        using var hardStop = new CancellationTokenSource();
        await using var _ = stoppingToken.Register(() =>
            hardStop.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, settings.ShutdownTimeoutSeconds - 5))));

        var loops = Enumerable.Range(0, settings.Concurrency).Select(i => LoopAsync(i, stoppingToken, hardStop.Token));
        await Task.WhenAll(loops);
        log.LogInformation("Consumer stopped");
    }

    private async Task LoopAsync(int index, CancellationToken stoppingToken, CancellationToken hardStop)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            heartbeat.Beat();
            IReadOnlyList<IQueueDelivery> batch;
            try
            {
                batch = await queue.ReceiveAsync(1, stoppingToken);
                backoff = TimeSpan.FromSeconds(1);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                WorkerMetrics.ReceiveErrors.Inc();
                log.LogError(ex, "Queue receive failed (loop {Loop}); backing off {Seconds}s", index, backoff.TotalSeconds);
                try { await Task.Delay(backoff, stoppingToken); } catch (OperationCanceledException) { break; }
                backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
                continue;
            }

            foreach (var delivery in batch)
            {
                heartbeat.Beat();
                try
                {
                    await processor.HandleAsync(delivery, hardStop);
                }
                catch (Exception ex)
                {
                    // Queue action itself failed. The message becomes visible again via the
                    // provider's lock/visibility timeout (or local in-flight recovery).
                    log.LogError(ex, "Failed to settle message (loop {Loop})", index);
                }
            }
        }
    }
}
