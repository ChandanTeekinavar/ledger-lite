using System.Diagnostics;
using LedgerLite.Worker.Data;
using LedgerLite.Worker.Jobs;
using LedgerLite.Worker.Pdf;
using LedgerLite.Worker.Queue;
using LedgerLite.Worker.Storage;

namespace LedgerLite.Worker;

public enum JobOutcome { Done, Retried, DeadLettered, Skipped }

/// <summary>Handles one queue delivery end to end, including the retry / dead-letter decision.</summary>
public sealed class ReceiptProcessor(
    IReceiptRepository repo,
    IObjectStorage storage,
    RetryPolicy retryPolicy,
    ILogger<ReceiptProcessor> log,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <param name="ct">Cancelled only when the host's shutdown timeout is exceeded.</param>
    public async Task<JobOutcome> HandleAsync(IQueueDelivery delivery, CancellationToken ct)
    {
        var job = delivery.Job;
        using var scope = log.BeginScope(new Dictionary<string, object?>
        {
            ["job_id"] = job?.JobId,
            ["receipt_id"] = job?.ReceiptId,
            ["delivery"] = delivery.DeliveryCount,
        });

        if (job is null)
        {
            log.LogError("Poison message, cannot parse job; dead-lettering. Body: {Body}", Truncate(delivery.Body));
            await delivery.DeadLetterAsync("unparseable message", ct);
            WorkerMetrics.Jobs.WithLabels("dead_letter").Inc();
            return JobOutcome.DeadLettered;
        }

        var sw = Stopwatch.StartNew();
        WorkerMetrics.InFlight.Inc();
        try
        {
            var receipt = await repo.GetAsync(job.ReceiptId, ct)
                          ?? throw new PermanentJobException($"receipt {job.ReceiptId} not found");

            if (receipt.PdfStatus == "done")
            {
                log.LogInformation("Receipt already processed; acknowledging duplicate delivery");
                await delivery.CompleteAsync(ct);
                WorkerMetrics.Jobs.WithLabels("skipped").Inc();
                return JobOutcome.Skipped;
            }

            await repo.MarkProcessingAsync(receipt.Id, delivery.DeliveryCount, ct);
            var original = await storage.GetAsync(receipt.ObjectKey, ct);
            var pdf = ReceiptPdfBuilder.Build(receipt, original, _clock.GetUtcNow());
            var pdfKey = $"pdfs/{receipt.InvoiceId}/{receipt.Id}.pdf";
            await storage.PutAsync(pdfKey, pdf, "application/pdf", ct);
            await repo.MarkDoneAsync(receipt.Id, pdfKey, ct);
            await delivery.CompleteAsync(ct);

            WorkerMetrics.PdfBytes.Inc(pdf.Length);
            WorkerMetrics.Jobs.WithLabels("done").Inc();
            log.LogInformation("PDF generated {PdfKey} ({Bytes} bytes) in {ElapsedMs} ms", pdfKey, pdf.Length, sw.ElapsedMilliseconds);
            return JobOutcome.Done;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return await HandleFailureAsync(delivery, job, ex, ct);
        }
        finally
        {
            WorkerMetrics.InFlight.Dec();
            WorkerMetrics.JobDuration.Observe(sw.Elapsed.TotalSeconds);
        }
    }

    private async Task<JobOutcome> HandleFailureAsync(IQueueDelivery delivery, JobMessage job, Exception ex, CancellationToken ct)
    {
        var permanent = ex is PermanentJobException;
        var decision = retryPolicy.Decide(delivery.DeliveryCount, permanent);
        var error = $"{ex.GetType().Name}: {ex.Message}";

        if (decision.Action == FailureAction.Retry)
        {
            log.LogWarning(ex, "Job failed (attempt {Attempt}/{Max}); retrying in {DelaySeconds}s",
                delivery.DeliveryCount, retryPolicy.MaxAttempts, decision.Delay.TotalSeconds);
            await TryAsync(() => repo.MarkRetryingAsync(job.ReceiptId, error, ct));
            await delivery.RetryAsync(decision.Delay, error, ct);
            WorkerMetrics.Jobs.WithLabels("retry").Inc();
            return JobOutcome.Retried;
        }

        log.LogError(ex, "Job failed permanently after {Attempt} attempt(s) (permanent={Permanent}); dead-lettering",
            delivery.DeliveryCount, permanent);
        await TryAsync(() => repo.MarkFailedAsync(job.ReceiptId, error, ct));
        await delivery.DeadLetterAsync(error, ct);
        WorkerMetrics.Jobs.WithLabels("dead_letter").Inc();
        return JobOutcome.DeadLettered;
    }

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception e)
        {
            // The DB may be the thing that is failing; the queue action must still happen.
            log.LogWarning(e, "Could not record job status in the database");
        }
    }

    private static string Truncate(string s) => s.Length <= 300 ? s : s[..300];
}
