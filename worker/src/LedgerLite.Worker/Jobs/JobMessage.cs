using System.Text.Json;
using System.Text.Json.Serialization;

namespace LedgerLite.Worker.Jobs;

/// <summary>Queue message published by the API. Same JSON shape on every provider.</summary>
public sealed record JobMessage
{
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("type")] public string Type { get; init; } = "receipt.pdf";
    [JsonPropertyName("receipt_id")] public Guid ReceiptId { get; init; }
    [JsonPropertyName("attempt")] public int Attempt { get; init; } = 1;
    [JsonPropertyName("enqueued_at")] public string? EnqueuedAt { get; init; }
    [JsonPropertyName("last_error")] public string? LastError { get; init; }

    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>Returns null when the body is not a valid job (a poison message).</summary>
    public static JobMessage? TryParse(string body)
    {
        try
        {
            var job = JsonSerializer.Deserialize<JobMessage>(body, Options);
            return job is { ReceiptId: var id } && id != Guid.Empty ? job : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);
}
