using Prometheus;

namespace LedgerLite.Worker;

public static class WorkerMetrics
{
    public static readonly Counter Jobs = Metrics.CreateCounter(
        "ledgerlite_worker_jobs_total", "Jobs handled by outcome",
        new CounterConfiguration { LabelNames = ["result"] }); // done | retry | dead_letter | skipped

    public static readonly Histogram JobDuration = Metrics.CreateHistogram(
        "ledgerlite_worker_job_duration_seconds", "Time to process one job",
        new HistogramConfiguration { Buckets = [0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30] });

    public static readonly Counter PdfBytes = Metrics.CreateCounter(
        "ledgerlite_worker_pdf_bytes_total", "Bytes of PDF output written to storage");

    public static readonly Counter ReceiveErrors = Metrics.CreateCounter(
        "ledgerlite_worker_receive_errors_total", "Errors while receiving from the queue");

    public static readonly Gauge InFlight = Metrics.CreateGauge(
        "ledgerlite_worker_jobs_in_flight", "Jobs currently being processed");

    /// <summary>
    /// Registers every series at startup so /metrics shows zeros instead of missing series
    /// (alerts such as rate(...{result="dead_letter"}[5m]) then work from the first scrape).
    /// </summary>
    public static void Initialise()
    {
        foreach (var result in new[] { "done", "retry", "dead_letter", "skipped" })
            Jobs.WithLabels(result);
        _ = (JobDuration, PdfBytes, ReceiveErrors, InFlight);
    }
}
