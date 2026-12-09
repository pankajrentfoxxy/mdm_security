using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Options;

namespace Rdc.Platform.Storage;

/// <summary>
/// Immutable (WORM) object storage for audit archives and digests (D5).
/// S3 API covers MinIO (dev) and AWS S3 Object Lock. Azure Blob immutable storage is a second
/// implementation to add when the Azure reference deployment is built (Phase 4/5).
/// </summary>
public interface IObjectStore
{
    Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct = default);
    Task<byte[]> GetAsync(string key, CancellationToken ct = default);
}

public sealed class S3StoreOptions
{
    public string ServiceUrl { get; set; } = "http://localhost:9000";
    public string Bucket { get; set; } = "rdc-audit";
    public string AccessKey { get; set; } = "";
    public string SecretKey { get; set; } = "";
    public string Region { get; set; } = "ap-south-1";
    /// <summary>Days of COMPLIANCE-mode retention applied per object. Default ~3 years.</summary>
    public int RetentionDays { get; set; } = 1096;
}

public sealed class S3ObjectStore(IOptions<S3StoreOptions> options) : IObjectStore, IDisposable
{
    private readonly S3StoreOptions _o = options.Value;
    private readonly AmazonS3Client _client = new(
        options.Value.AccessKey, options.Value.SecretKey,
        new AmazonS3Config { ServiceURL = options.Value.ServiceUrl, ForcePathStyle = true, AuthenticationRegion = options.Value.Region });

    public async Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct = default)
    {
        using var ms = new MemoryStream(content);
        await _client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = _o.Bucket,
            Key = key,
            InputStream = ms,
            ContentType = contentType,
            ObjectLockMode = ObjectLockMode.Compliance,
            ObjectLockRetainUntilDate = DateTime.UtcNow.AddDays(_o.RetentionDays),
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256,
        }, ct);
    }

    public async Task<byte[]> GetAsync(string key, CancellationToken ct = default)
    {
        using var resp = await _client.GetObjectAsync(_o.Bucket, key, ct);
        using var ms = new MemoryStream();
        await resp.ResponseStream.CopyToAsync(ms, ct);
        return ms.ToArray();
    }

    public void Dispose() => _client.Dispose();
}
