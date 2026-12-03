using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Google.Cloud.Storage.V1;

namespace LedgerLite.Worker.Storage;

public interface IObjectStorage
{
    Task<byte[]> GetAsync(string key, CancellationToken ct);
    Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct);
}

/// <summary>
/// S3 and S3-compatible stores (MinIO for CLOUD_PROVIDER=local). Credentials come from the
/// AWS default chain: env vars locally, EKS Pod Identity / IRSA on AWS.
/// </summary>
public sealed class S3ObjectStorage : IObjectStorage, IDisposable
{
    private readonly IAmazonS3 _s3;
    private readonly string _bucket;

    public S3ObjectStorage(string bucket, string? endpointUrl, string? region)
    {
        _bucket = bucket;
        if (endpointUrl is null)
        {
            _s3 = new AmazonS3Client();
            return;
        }
        var cfg = new AmazonS3Config
        {
            ServiceURL = endpointUrl,
            ForcePathStyle = true,
            AuthenticationRegion = region ?? "us-east-1",
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };
        _s3 = new AmazonS3Client(cfg);
    }

    public async Task<byte[]> GetAsync(string key, CancellationToken ct)
    {
        using var resp = await _s3.GetObjectAsync(_bucket, key, ct);
        using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    public async Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct)
    {
        using var ms = new MemoryStream(data);
        await _s3.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _bucket,
            Key = key,
            InputStream = ms,
            ContentType = contentType,
        }, ct);
    }

    public void Dispose() => _s3.Dispose();
}

/// <summary>Google Cloud Storage via Application Default Credentials (GKE Workload Identity).</summary>
public sealed class GcsObjectStorage(StorageClient client, string bucket) : IObjectStorage
{
    public static async Task<GcsObjectStorage> CreateAsync(string bucket) =>
        new(await StorageClient.CreateAsync(), bucket);

    public async Task<byte[]> GetAsync(string key, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await client.DownloadObjectAsync(bucket, key, ms, cancellationToken: ct);
        return ms.ToArray();
    }

    public async Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct)
    {
        using var ms = new MemoryStream(data);
        await client.UploadObjectAsync(bucket, key, contentType, ms, cancellationToken: ct);
    }
}

/// <summary>Azure Blob Storage via DefaultAzureCredential (AKS Workload Identity).</summary>
public sealed class AzureBlobObjectStorage(string accountUrl, string container) : IObjectStorage
{
    private readonly BlobContainerClient _container =
        new(new Uri($"{accountUrl.TrimEnd('/')}/{container}"), new DefaultAzureCredential());

    public async Task<byte[]> GetAsync(string key, CancellationToken ct)
    {
        var resp = await _container.GetBlobClient(key).DownloadContentAsync(ct);
        return resp.Value.Content.ToArray();
    }

    public async Task PutAsync(string key, byte[] data, string contentType, CancellationToken ct)
    {
        await _container.GetBlobClient(key).UploadAsync(new BinaryData(data),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }
}
