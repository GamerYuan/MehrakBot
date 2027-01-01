using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Telemetry;
using Mehrak.Infrastructure.Shared.Config;
using Mehrak.Infrastructure.Shared.Storage;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Mehrak.Infrastructure.Tests.Shared.Storage;

[Parallelizable(ParallelScope.All)]
public class ImageRepositoryTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task ListFilesAsync_EmptyListing_ReturnsEmptyList(bool nullObjects)
    {
        var s3 = new Mock<IAmazonS3>();
        s3.Setup(x => x.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response
            {
                S3Objects = nullObjects ? null : [],
                IsTruncated = null
            });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);
        using var cts = new CancellationTokenSource();

        var keys = await repository.ListFilesAsync("zzz/portrait_1191_", cts.Token);

        Assert.That(keys, Is.Empty);
        s3.Verify(x => x.ListObjectsV2Async(It.Is<ListObjectsV2Request>(r =>
            r.BucketName == "test-bucket" && r.Prefix == "zzz/portrait_1191_" &&
            r.ContinuationToken == null), cts.Token), Times.Once);
    }

    [Test]
    public async Task ListFilesAsync_NullIntermediatePage_PreservesKeysAndContinuesPagination()
    {
        var s3 = new Mock<IAmazonS3>();
        s3.SetupSequence(x => x.ListObjectsV2Async(It.IsAny<ListObjectsV2Request>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "zzz/portrait_1371_1.png" }],
                IsTruncated = true,
                NextContinuationToken = "page-2"
            })
            .ReturnsAsync(new ListObjectsV2Response
            {
                S3Objects = null,
                IsTruncated = true,
                NextContinuationToken = "page-3"
            })
            .ReturnsAsync(new ListObjectsV2Response
            {
                S3Objects = [new S3Object { Key = "zzz/portrait_1371_2.png" }],
                IsTruncated = false
            });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);

        var keys = await repository.ListFilesAsync("zzz/portrait_1371_");

        Assert.That(keys, Is.EqualTo(new[] { "zzz/portrait_1371_1.png", "zzz/portrait_1371_2.png" }));
        foreach (var key in keys)
            Assert.That(await repository.FileExistsAsync(key), Is.True);
        s3.Verify(x => x.ListObjectsV2Async(It.Is<ListObjectsV2Request>(r =>
            r.ContinuationToken == "page-2"), It.IsAny<CancellationToken>()), Times.Once);
        s3.Verify(x => x.ListObjectsV2Async(It.Is<ListObjectsV2Request>(r =>
            r.ContinuationToken == "page-3"), It.IsAny<CancellationToken>()), Times.Once);
        s3.Verify(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [TestCase(HttpStatusCode.OK, true)]
    [TestCase(HttpStatusCode.NotFound, false)]
    public async Task FileExistsAsync_ConcurrentMisses_RecheckCachedResultByExactKey(HttpStatusCode status, bool exists)
    {
        const string key = "genshin/avatar.png";
        var pending = new TaskCompletionSource<GetObjectMetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        s3.Setup(x => x.GetObjectMetadataAsync(It.Is<GetObjectMetadataRequest>(r => r.Key == key), default))
            .Returns(pending.Task);
        s3.Setup(x => x.GetObjectMetadataAsync(It.Is<GetObjectMetadataRequest>(r => r.Key == "genshin/Avatar.png"), default))
            .ReturnsAsync(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);

        var first = repository.FileExistsAsync(key);
        var second = repository.FileExistsAsync(key);
        Assert.That(await repository.FileExistsAsync("genshin/Avatar.png").WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        if (exists)
            pending.SetResult(new GetObjectMetadataResponse { HttpStatusCode = status });
        else
            pending.SetException(new AmazonS3Exception("missing") { StatusCode = status });

        Assert.That(await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5)), Is.All.EqualTo(exists));
        s3.Verify(x => x.GetObjectMetadataAsync(It.Is<GetObjectMetadataRequest>(r => r.Key == key), default), Times.Once);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task FileExistsAsync_InterruptedProbe_OtherCallersRetryWithoutSharingTheFailure(bool cancel)
    {
        const string key = "zzz/avatar.png";
        var pending = new TaskCompletionSource<GetObjectMetadataResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var s3 = new Mock<IAmazonS3>(MockBehavior.Strict);
        s3.SetupSequence(x => x.GetObjectMetadataAsync(It.Is<GetObjectMetadataRequest>(r => r.Key == key),
                It.IsAny<CancellationToken>()))
            .Returns(pending.Task)
            .ReturnsAsync(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK })
            .ReturnsAsync(new GetObjectMetadataResponse { HttpStatusCode = HttpStatusCode.OK });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);
        using var cancellation = new CancellationTokenSource();

        var first = repository.FileExistsAsync(key);
        var second = repository.FileExistsAsync(key);
        var cancelled = repository.FileExistsAsync(key, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(first.IsCompleted || second.IsCompleted, Is.False);

        if (cancel)
        {
            pending.SetCanceled();
            await Assert.CatchAsync<OperationCanceledException>(() => first);
        }
        else
        {
            pending.SetException(new AmazonS3Exception("retry") { StatusCode = HttpStatusCode.InternalServerError });
            Assert.That(await first, Is.False);
        }

        Assert.That(await second.WaitAsync(TimeSpan.FromSeconds(5)), Is.True);
        cache.Remove(key);
        Assert.That(await repository.FileExistsAsync(key), Is.True);
        s3.Verify(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3));
    }

    [Test]
    public async Task FileExistsAsync_NotFound_MarksExistenceProbeAndReturnsFalse()
    {
        var s3 = new Mock<IAmazonS3>();
        ExpectedDependencyKind observedKind = ExpectedDependencyKind.None;
        s3.Setup(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetObjectMetadataRequest, CancellationToken>((_, _) =>
                observedKind = ExpectedDependency.Current)
            .ThrowsAsync(new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);

        var exists = await repository.FileExistsAsync("genshin/test.png");

        Assert.Multiple(() =>
        {
            Assert.That(exists, Is.False);
            Assert.That(observedKind, Is.EqualTo(ExpectedDependencyKind.ExistenceProbe));
            Assert.That(ExpectedDependency.Current, Is.EqualTo(ExpectedDependencyKind.None));
        });
    }

    [Test]
    public async Task FileExistsAsync_NotFound_DoesNotLogAnError()
    {
        var s3 = new Mock<IAmazonS3>();
        s3.Setup(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = new CapturingLogger<ImageRepository>();
        var repository = CreateRepository(s3.Object, cache, logger);

        var exists = await repository.FileExistsAsync("genshin/test.png");

        Assert.Multiple(() =>
        {
            Assert.That(exists, Is.False);
            Assert.That(logger.Levels, Does.Not.Contain(LogLevel.Error));
        });
    }

    [Test]
    public async Task FileExistsAsync_MissingBucket_LogsErrorAndReturnsFalse()
    {
        var s3 = new Mock<IAmazonS3>();
        s3.Setup(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("bucket missing")
            {
                StatusCode = HttpStatusCode.NotFound,
                ErrorCode = "NoSuchBucket"
            });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = new CapturingLogger<ImageRepository>();
        var repository = CreateRepository(s3.Object, cache, logger);

        var exists = await repository.FileExistsAsync("genshin/test.png");

        Assert.Multiple(() =>
        {
            Assert.That(exists, Is.False);
            Assert.That(logger.Levels, Does.Contain(LogLevel.Error));
        });
    }

    [Test]
    public async Task FileExistsAsync_ServerError_ReturnsFalseAndLogsError()
    {
        var s3 = new Mock<IAmazonS3>();
        s3.Setup(x => x.GetObjectMetadataAsync(It.IsAny<GetObjectMetadataRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AmazonS3Exception("denied") { StatusCode = HttpStatusCode.InternalServerError });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = new CapturingLogger<ImageRepository>();
        var repository = CreateRepository(s3.Object, cache, logger);

        var exists = await repository.FileExistsAsync("genshin/test.png");

        Assert.Multiple(() =>
        {
            Assert.That(exists, Is.False);
            Assert.That(logger.Levels, Does.Contain(LogLevel.Error));
        });
    }

    [Test]
    public async Task DownloadFileToStreamAsync_PreservesImageBytesAfterResponseIsDisposed()
    {
        byte[] bytes = [1, 2, 3, 4, 5];
        using var source = new MemoryStream(bytes);
        var s3 = new Mock<IAmazonS3>();
        s3.Setup(x => x.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GetObjectResponse
            {
                HttpStatusCode = HttpStatusCode.OK,
                ContentLength = bytes.Length,
                ResponseStream = source
            });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);

        await using var result = await repository.DownloadFileToStreamAsync("hsr/test.png");

        Assert.That(source.CanRead, Is.False);
        Assert.That(result.Position, Is.Zero);
        using var copy = new MemoryStream();
        await result.CopyToAsync(copy);
        Assert.That(copy.ToArray(), Is.EqualTo(bytes));
        Assert.That(await repository.FileExistsAsync("hsr/test.png"), Is.True);
    }

    [Test]
    public async Task DownloadFileToStreamAsync_NotFound_IsNotMarkedAsExistenceProbe()
    {
        var s3 = new Mock<IAmazonS3>();
        ExpectedDependencyKind observedKind = ExpectedDependencyKind.ExistenceProbe;
        s3.Setup(x => x.GetObjectAsync(It.IsAny<GetObjectRequest>(), It.IsAny<CancellationToken>()))
            .Callback<GetObjectRequest, CancellationToken>((_, _) => observedKind = ExpectedDependency.Current)
            .ThrowsAsync(new AmazonS3Exception("missing") { StatusCode = HttpStatusCode.NotFound });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var repository = CreateRepository(s3.Object, cache);

        await Assert.ThrowsAsync<ImageNotFoundException>(async () =>
            await repository.DownloadFileToStreamAsync("genshin/test.png"));
        Assert.Multiple(() =>
        {
            Assert.That(observedKind, Is.EqualTo(ExpectedDependencyKind.None));
            Assert.That(ExpectedDependency.Current, Is.EqualTo(ExpectedDependencyKind.None));
        });
    }

    [Test]
    public void InvalidateCache_LogsKeyWithoutLineBreaksAndKeepsRawCacheKey()
    {
        const string key = "genshin/a\u001b[2J\r\nSPLIT\u000b\u000c\u0085B\u2028C\u2029D.png";
        var s3 = new Mock<IAmazonS3>();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var logger = new CapturingLogger<ImageRepository>();
        var repository = CreateRepository(s3.Object, cache, logger);

        repository.InvalidateCache(key);

        Assert.Multiple(() =>
        {
            var message = logger.Messages.Single();
            Assert.That(message.IndexOfAny(['\r', '\n', '\u0085', '\u2028', '\u2029']), Is.EqualTo(-1));
            Assert.That(message.Any(char.IsControl), Is.False);
            Assert.That(message, Does.Contain("genshin/a[2J"));
            Assert.That(cache.TryGetValue(key, out var cached), Is.True);
            Assert.That(cached, Is.False);
        });
    }

    private static ImageRepository CreateRepository(IAmazonS3 s3, IMemoryCache cache) =>
        new(s3, Options.Create(new S3StorageConfig { Bucket = "test-bucket" }),
            NullLogger<ImageRepository>.Instance, cache);

    private static ImageRepository CreateRepository(IAmazonS3 s3, IMemoryCache cache,
        ILogger<ImageRepository> logger) =>
        new(s3, Options.Create(new S3StorageConfig { Bucket = "test-bucket" }), logger, cache);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogLevel> Levels { get; } = [];
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NoopScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class NoopScope : IDisposable
    {
        public static NoopScope Instance { get; } = new();
        public void Dispose() { }
    }
}
