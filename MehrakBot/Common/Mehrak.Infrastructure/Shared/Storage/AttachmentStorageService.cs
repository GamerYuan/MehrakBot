using System.Buffers;
using System.IO;
using System.Net;
using System.Net.Http;
using Amazon.S3;
using Amazon.S3.Model;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.Shared.Telemetry;
using Mehrak.Infrastructure.Shared.Config;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Mehrak.Infrastructure.Shared.Storage;

public sealed class AttachmentStorageService : IAttachmentStorageService
{
    private static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789abcdefABCDEF");

    private readonly IAmazonS3 m_S3;
    private readonly string m_Bucket;
    private readonly ILogger<AttachmentStorageService> m_Logger;

    public AttachmentStorageService(IAmazonS3 s3, IOptions<AttachmentStorageConfig> attachmentConfig, ILogger<AttachmentStorageService> logger)
    {
        m_S3 = s3;
        m_Bucket = attachmentConfig.Value.Bucket;
        if (string.IsNullOrEmpty(m_Bucket))
            throw new InvalidOperationException("AttachmentStorage:Bucket is not configured");
        m_Logger = logger;
    }

    public async Task<bool> StoreAsync(string storageFileName, Stream stream, CancellationToken cancellationToken = default)
    {
        if (stream == Stream.Null)
            return false;

        if (stream.CanSeek)
            stream.Position = 0;

        var extension = Path.GetExtension(storageFileName);
        var objectKey = storageFileName;

        var contentType = ResolveContentType(extension);

        var putReq = new PutObjectRequest
        {
            BucketName = m_Bucket,
            Key = objectKey,
            InputStream = stream,
            AutoCloseStream = false,
            ContentType = contentType ?? "application/octet-stream",
        };

        if (!string.IsNullOrEmpty(contentType))
        {
            putReq.Metadata["content-type"] = contentType;
        }

        var response = await m_S3.PutObjectAsync(putReq, cancellationToken).ConfigureAwait(false);
        var success = (int)response.HttpStatusCode >= 200 && (int)response.HttpStatusCode < 300;

        if (!success)
        {
            m_Logger.LogError("Failed to upload attachment {FileName} to {ObjectKey}", storageFileName, objectKey);
            return false;
        }

        m_Logger.LogDebug("Stored attachment {FileName} as {ObjectKey}", storageFileName, objectKey);
        return true;
    }

    public async Task<AttachmentDownloadResult?> DownloadAsync(string storageFileName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageFileName) || !IsValidStorageFileName(storageFileName))
            return null;

        var objectKey = storageFileName;
        var getReq = new GetObjectRequest
        {
            BucketName = m_Bucket,
            Key = objectKey,
        };

        MemoryStream stream;

        try
        {
            using var response = await m_S3.GetObjectAsync(getReq, cancellationToken).ConfigureAwait(false);

            if ((int)response.HttpStatusCode >= 300)
                return null;

            stream = await S3DownloadBuffer.ReadAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (HttpIOException)
        {
            // Metadata exists (HEAD 200) but the backing data was reclaimed; treat as unavailable.
            m_Logger.LogDebug("Attachment {FileName} metadata exists but data is unavailable", storageFileName);
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        if (stream.Length == 0)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }

        var contentType = ResolveContentType(Path.GetExtension(storageFileName));
        return new AttachmentDownloadResult(stream, contentType);
    }

    public async Task<bool> ExistsAsync(string storageFileName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(storageFileName) || !IsValidStorageFileName(storageFileName))
            return false;
        var objectKey = storageFileName;
        var metadataReq = new GetObjectMetadataRequest
        {
            BucketName = m_Bucket,
            Key = objectKey,
        };
        try
        {
            using var probe = ExpectedDependency.Begin(ExpectedDependencyKind.ExistenceProbe);
            var response = await m_S3.GetObjectMetadataAsync(metadataReq, cancellationToken).ConfigureAwait(false);
            return (int)response.HttpStatusCode >= 200 && (int)response.HttpStatusCode < 300;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound && IsMissingBucket(ex))
        {
            m_Logger.LogError(ex, "Attachment storage bucket {Bucket} was not found while probing {FileName}; check the AttachmentStorage configuration",
                m_Bucket, storageFileName);
            return false;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public bool IsValidStorageFileName(string storageFileName)
    {
        if (string.IsNullOrWhiteSpace(storageFileName))
            return false;

        var safeName = Path.GetFileName(storageFileName);
        if (!ReferenceEquals(storageFileName, safeName))
            return false;

        const int expectedHashLength = 64;
        var span = safeName.AsSpan();
        if (span.Length < expectedHashLength ||
            (span.Length > expectedHashLength && span[expectedHashLength] != '.') ||
            span[..expectedHashLength].ContainsAnyExcept(HexDigits))
            return false;

        foreach (var ch in span[expectedHashLength..])
        {
            if (char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_')
                continue;
            return false;
        }

        return true;
    }

    private static string ResolveContentType(string? extension)
    {
        return extension?.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".svg" => "image/svg+xml",
            _ => "application/octet-stream"
        };
    }

    private static bool IsMissingBucket(AmazonS3Exception exception)
    {
        return string.Equals(exception.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase);
    }
}
