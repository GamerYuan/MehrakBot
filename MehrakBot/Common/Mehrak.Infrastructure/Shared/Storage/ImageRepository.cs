#region

using System.Collections.Concurrent;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Telemetry;
using Mehrak.Infrastructure.Shared.Config;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#endregion

namespace Mehrak.Infrastructure.Shared.Storage;

public class ImageRepository : IImageRepository
{
    private readonly IAmazonS3 m_S3;
    private readonly ILogger<ImageRepository> m_Logger;
    private readonly string m_Bucket;
    private readonly IMemoryCache m_ExistsCache;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> m_Probes = new(StringComparer.Ordinal);

    public ImageRepository(IAmazonS3 s3, IOptions<S3StorageConfig> options, ILogger<ImageRepository> logger, IMemoryCache existsCache)
    {
        m_S3 = s3;
        m_Bucket = options.Value.Bucket ?? throw new ArgumentNullException(nameof(options.Value.Bucket));
        m_Logger = logger;
        m_ExistsCache = existsCache;
    }

    public async Task<bool> UploadFileAsync(string fileName, Stream sourceStream,
        string? contentType = null, CancellationToken cancellationToken = default)
    {
        m_Logger.LogDebug("Uploading file to S3: {FileName}", Sanitize(fileName));

        if (sourceStream.CanSeek) sourceStream.Position = 0;

        var putReq = new PutObjectRequest
        {
            BucketName = m_Bucket,
            Key = fileName,
            InputStream = sourceStream,
            AutoCloseStream = false,
            ContentType = contentType ?? "application/octet-stream"
        };

        if (!string.IsNullOrEmpty(contentType))
        {
            putReq.Metadata["content-type"] = contentType;
        }

        var response = await m_S3.PutObjectAsync(putReq, cancellationToken).ConfigureAwait(false);

        var success = (int)response.HttpStatusCode >= 200 && (int)response.HttpStatusCode < 300;
        if (success)
        {
            m_ExistsCache.Set(fileName, true, CreateExistsCacheOptions());
        }
        else
        {
            m_Logger.LogError("Failed to upload file {FileName} to S3. Status code: {StatusCode}", Sanitize(fileName), response.HttpStatusCode);
        }

        return success;
    }

    public async Task<Stream> DownloadFileToStreamAsync(string fileName, CancellationToken cancellationToken = default)
    {
        try
        {
            m_Logger.LogDebug("Downloading file from S3: {FileName}", Sanitize(fileName));

            var getReq = new GetObjectRequest
            {
                BucketName = m_Bucket,
                Key = fileName,
            };

            using var response = await m_S3.GetObjectAsync(getReq, cancellationToken).ConfigureAwait(false);

            if ((int)response.HttpStatusCode >= 300) return Stream.Null;
            m_ExistsCache.Set(fileName, true, CreateExistsCacheOptions());

            return await S3DownloadBuffer.ReadAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            m_Logger.LogWarning("File {FileName} not found in S3 bucket {Bucket}", Sanitize(fileName), m_Bucket);
            m_ExistsCache.Set(fileName, false, CreateExistsCacheOptions());
            throw new ImageNotFoundException(fileName);
        }
    }

    public async Task DeleteFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        m_Logger.LogDebug("Deleting file from S3: {FileName}", fileName);

        var delReq = new DeleteObjectRequest
        {
            BucketName = m_Bucket,
            Key = fileName
        };
        await m_S3.DeleteObjectAsync(delReq, cancellationToken).ConfigureAwait(false);
        m_ExistsCache.Set(fileName, false, CreateExistsCacheOptions());
    }

    public async Task<bool> FileExistsAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (m_ExistsCache.TryGetValue(fileName, out bool exists))
        {
            m_Logger.LogDebug("File existence found in cache: {Exists}", exists);
            return exists;
        }

        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = m_Probes.GetOrAdd(fileName, pending);
        if (owner != pending)
        {
            // Recheck the cache so invalidations are respected and a failed probe can be retried independently.
            await owner.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (m_ExistsCache.TryGetValue(fileName, out exists))
            {
                m_Logger.LogDebug("File existence found in cache: {Exists}", exists);
                return exists;
            }
        }

        try
        {
            m_Logger.LogDebug("Checking if file exists in S3: {FileNameInDb}", fileName);
            var headReq = new GetObjectMetadataRequest
            {
                BucketName = m_Bucket,
                Key = fileName
            };

            using var probe = ExpectedDependency.Begin(ExpectedDependencyKind.ExistenceProbe);
            var response = await m_S3.GetObjectMetadataAsync(headReq, cancellationToken).ConfigureAwait(false);
            exists = (int)response.HttpStatusCode >= 200 && (int)response.HttpStatusCode < 300;
            m_ExistsCache.Set(fileName, exists, CreateExistsCacheOptions());
            return exists;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound && IsMissingBucket(ex))
        {
            m_Logger.LogError(ex, "GetObjectMetadata did not find bucket {Bucket} for file {FileName}; check the Storage configuration",
                m_Bucket, Sanitize(fileName));
            m_ExistsCache.Set(fileName, false, CreateExistsCacheOptions());
            return false;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            exists = false;
            m_ExistsCache.Set(fileName, false, CreateExistsCacheOptions());
            return false;
        }
        catch (AmazonS3Exception ex)
        {
            m_Logger.LogError(ex, "GetObjectMetadata failed for file {FileName} in bucket {Bucket}", fileName, m_Bucket);
            return false;
        }
        finally
        {
            if (owner == pending)
            {
                m_Probes.TryRemove(fileName, out _);
                pending.SetResult();
            }
        }
    }

    public async Task<List<string>> ListFilesAsync(string prefix = "", CancellationToken cancellationToken = default)
    {
        m_Logger.LogDebug("Listing files in S3 bucket {Bucket} with prefix {Prefix}", m_Bucket, prefix);

        var keys = new List<string>();
        string? continuationToken = null;

        do
        {
            var listReq = new ListObjectsV2Request
            {
                BucketName = m_Bucket,
                Prefix = prefix,
                ContinuationToken = continuationToken,
                MaxKeys = 1000
            };

            var response = await m_S3.ListObjectsV2Async(listReq, cancellationToken).ConfigureAwait(false);

            if (response.S3Objects is { } objects)
                keys.AddRange(objects.Select(o => o.Key));
            continuationToken = response.IsTruncated ?? false ? response.NextContinuationToken : null;

        } while (continuationToken != null);

        foreach (var key in keys)
        {
            m_Logger.LogDebug("Found file in S3: {Key}", key);
            m_ExistsCache.Set(key, true, CreateExistsCacheOptions());
        }

        return keys;
    }

    public void InvalidateCache(string fileName)
    {
        m_Logger.LogDebug("Invalidating cache for file: {FileName}", Sanitize(fileName));
        m_ExistsCache.Set(fileName, false, CreateExistsCacheOptions());
    }

    private static MemoryCacheEntryOptions CreateExistsCacheOptions()
    {
        return new MemoryCacheEntryOptions()
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
        };
    }

    private static bool IsMissingBucket(AmazonS3Exception exception)
    {
        return string.Equals(exception.ErrorCode, "NoSuchBucket", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Removes control characters, Unicode line separators and paragraph separators from a logged key so it cannot
    /// forge additional log lines or inject terminal escapes. Only the logged projection changes; the key used for
    /// storage and cache lookups keeps its original value.
    /// </summary>
    private static string Sanitize(string value)
    {
        // Explicit line-break removal keeps the projection recognizable as log-forging sanitization.
        var withoutLineBreaks = value.Replace("\r", "").Replace("\n", "");
        var builder = new StringBuilder(withoutLineBreaks.Length);

        foreach (var character in withoutLineBreaks)
        {
            if (char.IsControl(character) || character is '\u2028' or '\u2029')
                continue;

            builder.Append(character);
        }

        return builder.ToString();
    }
}
