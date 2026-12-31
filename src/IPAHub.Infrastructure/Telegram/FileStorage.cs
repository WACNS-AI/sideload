using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using IPAHub.Application.Ports;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>A Cloudflare R2 bucket and the public address its files are served from.</summary>
public sealed record FileStorageSettings(string AccountId, string Bucket, string AccessKeyId, string SecretAccessKey, string PublicBaseUrl)
{
    /// <summary>Never prints the keys.</summary>
    public override string ToString() => $"FileStorageSettings {{ Bucket = {Bucket} }}";

    public static string ObjectKey(string fileKey) => "telegram/" + fileKey;
    public string UrlOf(string objectKey) => $"{PublicBaseUrl}/{objectKey}";
}

public interface IFileStorage
{
    /// <summary>Stores the parts, in order, as one public file and returns its SHA-256. A failed upload leaves nothing behind.</summary>
    Task<string> UploadAsync(FileStorageSettings settings, string key, string fileName, long size, IAsyncEnumerable<byte[]> parts, CancellationToken ct);
    /// <summary>Deleting a file that is not there succeeds.</summary>
    Task DeleteAsync(FileStorageSettings settings, string key, CancellationToken ct);
    /// <summary>Writes a small file, reads it back from the public address and deletes it. Null when all of that worked,
    /// otherwise what did not.</summary>
    Task<string?> CheckAsync(FileStorageSettings settings, CancellationToken ct);
}

/// <summary>Cloudflare R2 through its S3 interface. The endpoint is built from the account ID, so the keys can go nowhere else.</summary>
public sealed class R2FileStorage(ISafeFetcher fetcher, string? testEndpoint = null) : IFileStorage
{
    private const int PartSize = 16 * 1024 * 1024;

    private AmazonS3Client Client(FileStorageSettings s) => new(new BasicAWSCredentials(s.AccessKeyId, s.SecretAccessKey), new AmazonS3Config
    {
        ServiceURL = testEndpoint ?? $"https://{s.AccountId}.r2.cloudflarestorage.com",
        AuthenticationRegion = testEndpoint is null ? "auto" : "us-east-1",
        ForcePathStyle = true,
        // R2 refuses the checksum trailers the SDK adds by default.
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
        ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        Timeout = TimeSpan.FromMinutes(5),
        MaxErrorRetry = 3,
    });

    public async Task<string> UploadAsync(FileStorageSettings settings, string key, string fileName, long size, IAsyncEnumerable<byte[]> parts, CancellationToken ct)
    {
        using var client = Client(settings);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var start = new InitiateMultipartUploadRequest { BucketName = settings.Bucket, Key = key, ContentType = "application/octet-stream" };
        start.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        // A cached copy would outlive a takedown.
        start.Headers.CacheControl = "no-store";
        var upload = await client.InitiateMultipartUploadAsync(start, ct);
        try
        {
            var done = new List<PartETag>();
            using var buffer = new MemoryStream(PartSize);
            long total = 0;
            async Task FlushAsync()
            {
                buffer.Position = 0;
                var number = done.Count + 1;
                var response = await client.UploadPartAsync(new UploadPartRequest
                {
                    BucketName = settings.Bucket, Key = key, UploadId = upload.UploadId, PartNumber = number, PartSize = buffer.Length,
                    // One signature over the whole part: R2 has no chunked signing.
                    InputStream = new MemoryStream(buffer.GetBuffer(), 0, (int)buffer.Length, writable: false), UseChunkEncoding = false,
                }, ct);
                done.Add(new PartETag(number, response.ETag));
                buffer.SetLength(0);
            }

            await foreach (var part in parts.WithCancellation(ct))
            {
                hash.AppendData(part);
                total += part.Length;
                // Every part but the last must have the same size.
                var taken = Math.Min(part.Length, PartSize - (int)buffer.Length);
                buffer.Write(part, 0, taken);
                if (buffer.Length < PartSize) continue;
                await FlushAsync();
                buffer.Write(part, taken, part.Length - taken);
            }

            if (total != size) throw new InvalidDataException($"The file has {total} bytes instead of {size}.");
            if (buffer.Length > 0) await FlushAsync();
            await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = settings.Bucket, Key = key, UploadId = upload.UploadId, PartETags = done,
            }, ct);
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                await client.AbortMultipartUploadAsync(settings.Bucket, key, upload.UploadId, limit.Token);
            }
            catch (Exception ex) when (IsStorageError(ex) || ex is OperationCanceledException)
            {
                // R2 drops unfinished uploads by itself after seven days.
            }

            throw;
        }
    }

    public async Task DeleteAsync(FileStorageSettings settings, string key, CancellationToken ct)
    {
        using var client = Client(settings);
        await client.DeleteObjectAsync(settings.Bucket, key, ct);
    }

    public async Task<string?> CheckAsync(FileStorageSettings settings, CancellationToken ct)
    {
        var key = $"check/{Guid.NewGuid():N}.txt";
        var content = Guid.NewGuid().ToByteArray();
        try
        {
            await UploadAsync(settings, key, "check.txt", content.Length, One(content), ct);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return "Cloudflare did not accept a test file: " + Explain(ex);
        }

        var read = await fetcher.GetAsync(new FetchRequest(settings.UrlOf(key), null, null, 1024, 1024, TimeSpan.FromSeconds(20)), ct);
        try
        {
            await DeleteAsync(settings, key, ct);
        }
        catch (Exception ex) when (IsStorageError(ex))
        {
            return "The keys can store files but not delete them: " + Explain(ex);
        }

        return read.Status == FetchStatus.Ok && read.Body.AsSpan().SequenceEqual(content) ? null
            : $"The test file was stored, but it could not be read from the public address ({read.ErrorCode ?? "other content"}).";
    }

    public static bool IsStorageError(Exception ex) => ex is AmazonServiceException or AmazonClientException or HttpRequestException;

    /// <summary>The error code only: a message can repeat parts of the request.</summary>
    public static string Explain(Exception ex) => ex is AmazonServiceException { ErrorCode: { Length: > 0 } code } ? code : "no connection";

    private static async IAsyncEnumerable<byte[]> One(byte[] content)
    {
        await Task.CompletedTask;
        yield return content;
    }
}
