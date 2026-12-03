using System.Text;
using LedgerLite.Worker.Data;
using LedgerLite.Worker.Jobs;
using LedgerLite.Worker.Pdf;
using LedgerLite.Worker.Queue;
using LedgerLite.Worker.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace LedgerLite.Worker.Tests;

internal static class Samples
{
    // 1x1 PNG
    public static readonly byte[] Png = Convert.FromHexString(
        "89504E470D0A1A0A0000000D4948445200000001000000010806000000" +
        "1F15C4890000000D49444154789C6360F8CF00000301010018DD8DB00000000049454E44AE426082");

    public static ReceiptInfo Receipt(Guid id, string contentType = "image/png", string status = "pending") => new(
        id, Guid.NewGuid(), "INV-20261203-ABC123", "Acme Traders", 1499.50m, "INR", new DateOnly(2026, 12, 3),
        "receipt.png", contentType, Png.Length, new string('a', 64), $"receipts/x/{id}/receipt.png", status,
        DateTimeOffset.UtcNow);
}

public class ReceiptPdfBuilderTests
{
    [Theory]
    [InlineData("image/png")]
    [InlineData("application/pdf")]
    public void Builds_a_valid_pdf(string contentType)
    {
        var pdf = ReceiptPdfBuilder.Build(Samples.Receipt(Guid.NewGuid(), contentType), Samples.Png, DateTimeOffset.UtcNow);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.True(pdf.Length > 500);
    }

    [Fact]
    public void Corrupt_image_still_produces_pdf()
    {
        var pdf = ReceiptPdfBuilder.Build(Samples.Receipt(Guid.NewGuid()), [1, 2, 3], DateTimeOffset.UtcNow);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
    }
}

public class ReceiptProcessorTests
{
    private readonly FakeRepo _repo = new();
    private readonly FakeStorage _storage = new();
    private ReceiptProcessor Processor() =>
        new(_repo, _storage, new RetryPolicy(3, TimeSpan.FromSeconds(5)), NullLogger<ReceiptProcessor>.Instance);

    private static FakeDelivery Delivery(Guid receiptId, int count = 1) =>
        new(new JobMessage { JobId = "j", ReceiptId = receiptId, Attempt = count }.ToJson(), count);

    [Fact]
    public async Task Success_writes_pdf_marks_done_and_completes()
    {
        var id = Guid.NewGuid();
        var r = Samples.Receipt(id);
        _repo.Receipts[id] = r;
        _storage.Objects[r.ObjectKey] = Samples.Png;
        var d = Delivery(id);

        var outcome = await Processor().HandleAsync(d, CancellationToken.None);

        Assert.Equal(JobOutcome.Done, outcome);
        Assert.Equal("completed", d.Result);
        var key = $"pdfs/{r.InvoiceId}/{id}.pdf";
        Assert.True(_storage.Objects.ContainsKey(key));
        Assert.Equal(("done", key), _repo.Status[id]);
    }

    [Fact]
    public async Task Transient_failure_retries_and_marks_pending()
    {
        var id = Guid.NewGuid();
        _repo.Receipts[id] = Samples.Receipt(id); // object missing from storage -> KeyNotFoundException
        var d = Delivery(id, count: 1);

        var outcome = await Processor().HandleAsync(d, CancellationToken.None);

        Assert.Equal(JobOutcome.Retried, outcome);
        Assert.Equal("retry:5", d.Result);
        Assert.Equal("pending", _repo.Status[id].Status);
    }

    [Fact]
    public async Task Failure_on_last_attempt_dead_letters_and_marks_failed()
    {
        var id = Guid.NewGuid();
        _repo.Receipts[id] = Samples.Receipt(id);
        var d = Delivery(id, count: 3);

        var outcome = await Processor().HandleAsync(d, CancellationToken.None);

        Assert.Equal(JobOutcome.DeadLettered, outcome);
        Assert.StartsWith("dead_letter", d.Result);
        Assert.Equal("failed", _repo.Status[id].Status);
    }

    [Fact]
    public async Task Missing_receipt_is_permanent_and_dead_letters_at_once()
    {
        var d = Delivery(Guid.NewGuid(), count: 1);
        Assert.Equal(JobOutcome.DeadLettered, await Processor().HandleAsync(d, CancellationToken.None));
        Assert.Contains("not found", d.Result);
    }

    [Fact]
    public async Task Poison_message_dead_letters()
    {
        var d = new FakeDelivery("{{garbage", 1);
        Assert.Equal(JobOutcome.DeadLettered, await Processor().HandleAsync(d, CancellationToken.None));
    }

    [Fact]
    public async Task Already_done_receipt_is_acknowledged_without_work()
    {
        var id = Guid.NewGuid();
        _repo.Receipts[id] = Samples.Receipt(id, status: "done");
        var d = Delivery(id);
        Assert.Equal(JobOutcome.Skipped, await Processor().HandleAsync(d, CancellationToken.None));
        Assert.Equal("completed", d.Result);
        Assert.Empty(_storage.Objects);
    }

    private sealed class FakeDelivery(string body, int count) : IQueueDelivery
    {
        public string Body => body;
        public JobMessage? Job { get; } = JobMessage.TryParse(body);
        public int DeliveryCount => count;
        public string? Result { get; private set; }

        public Task CompleteAsync(CancellationToken ct) { Result = "completed"; return Task.CompletedTask; }
        public Task RetryAsync(TimeSpan delay, string error, CancellationToken ct) { Result = $"retry:{delay.TotalSeconds}"; return Task.CompletedTask; }
        public Task DeadLetterAsync(string reason, CancellationToken ct) { Result = $"dead_letter:{reason}"; return Task.CompletedTask; }
    }

    private sealed class FakeRepo : IReceiptRepository
    {
        public Dictionary<Guid, ReceiptInfo> Receipts { get; } = [];
        public Dictionary<Guid, (string Status, string? Detail)> Status { get; } = [];

        public Task<ReceiptInfo?> GetAsync(Guid id, CancellationToken ct) => Task.FromResult(Receipts.GetValueOrDefault(id));
        public Task MarkProcessingAsync(Guid id, int attempt, CancellationToken ct) { Status[id] = ("processing", null); return Task.CompletedTask; }
        public Task MarkDoneAsync(Guid id, string pdfKey, CancellationToken ct) { Status[id] = ("done", pdfKey); return Task.CompletedTask; }
        public Task MarkRetryingAsync(Guid id, string error, CancellationToken ct) { Status[id] = ("pending", error); return Task.CompletedTask; }
        public Task MarkFailedAsync(Guid id, string error, CancellationToken ct) { Status[id] = ("failed", error); return Task.CompletedTask; }
    }

    private sealed class FakeStorage : IObjectStorage
    {
        public Dictionary<string, byte[]> Objects { get; } = [];
        public Task<byte[]> GetAsync(string key, CancellationToken ct) =>
            Objects.TryGetValue(key, out var v) ? Task.FromResult(v) : throw new KeyNotFoundException(key);
        public Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct) { Objects[key] = data; return Task.CompletedTask; }
    }
}
