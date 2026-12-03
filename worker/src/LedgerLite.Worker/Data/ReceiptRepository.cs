using Npgsql;

namespace LedgerLite.Worker.Data;

public sealed record ReceiptInfo(
    Guid Id,
    Guid InvoiceId,
    string InvoiceNumber,
    string CustomerName,
    decimal Amount,
    string Currency,
    DateOnly IssuedOn,
    string Filename,
    string ContentType,
    long SizeBytes,
    string Sha256,
    string ObjectKey,
    string PdfStatus,
    DateTimeOffset UploadedAt);

public interface IReceiptRepository
{
    Task<ReceiptInfo?> GetAsync(Guid receiptId, CancellationToken ct);
    Task MarkProcessingAsync(Guid receiptId, int attempt, CancellationToken ct);
    Task MarkDoneAsync(Guid receiptId, string pdfKey, CancellationToken ct);
    Task MarkRetryingAsync(Guid receiptId, string error, CancellationToken ct);
    Task MarkFailedAsync(Guid receiptId, string error, CancellationToken ct);
}

public sealed class ReceiptRepository(NpgsqlDataSource dataSource) : IReceiptRepository
{
    public async Task<ReceiptInfo?> GetAsync(Guid receiptId, CancellationToken ct)
    {
        await using var cmd = dataSource.CreateCommand("""
            SELECT r.id, r.invoice_id, i.number, i.customer_name, i.amount, i.currency, i.issued_on,
                   r.filename, r.content_type, r.size_bytes, r.sha256, r.object_key, r.pdf_status, r.created_at
            FROM receipts r JOIN invoices i ON i.id = r.invoice_id
            WHERE r.id = $1
            """);
        cmd.Parameters.AddWithValue(receiptId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return new ReceiptInfo(
            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetString(3),
            reader.GetDecimal(4), reader.GetString(5), reader.GetFieldValue<DateOnly>(6),
            reader.GetString(7), reader.GetString(8), reader.GetInt64(9), reader.GetString(10),
            reader.GetString(11), reader.GetString(12), reader.GetFieldValue<DateTimeOffset>(13));
    }

    public Task MarkProcessingAsync(Guid receiptId, int attempt, CancellationToken ct) => ExecAsync("""
        UPDATE receipts SET pdf_status = 'processing', attempts = $2, updated_at = now()
        WHERE id = $1 AND pdf_status <> 'done'
        """, ct, receiptId, attempt);

    public Task MarkDoneAsync(Guid receiptId, string pdfKey, CancellationToken ct) => ExecAsync("""
        UPDATE receipts SET pdf_status = 'done', pdf_key = $2, last_error = NULL,
               processed_at = now(), updated_at = now()
        WHERE id = $1
        """, ct, receiptId, pdfKey);

    public Task MarkRetryingAsync(Guid receiptId, string error, CancellationToken ct) => ExecAsync("""
        UPDATE receipts SET pdf_status = 'pending', last_error = $2, updated_at = now()
        WHERE id = $1 AND pdf_status <> 'done'
        """, ct, receiptId, Truncate(error));

    public Task MarkFailedAsync(Guid receiptId, string error, CancellationToken ct) => ExecAsync("""
        UPDATE receipts SET pdf_status = 'failed', last_error = $2, processed_at = now(), updated_at = now()
        WHERE id = $1 AND pdf_status <> 'done'
        """, ct, receiptId, Truncate(error));

    private async Task ExecAsync(string sql, CancellationToken ct, params object[] args)
    {
        await using var cmd = dataSource.CreateCommand(sql);
        foreach (var a in args) cmd.Parameters.AddWithValue(a);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static string Truncate(string s) => s.Length <= 2000 ? s : s[..2000];
}
