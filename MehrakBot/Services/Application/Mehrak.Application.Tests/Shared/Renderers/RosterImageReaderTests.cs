using Mehrak.Application.Shared.Renderers;
using Mehrak.Domain.Image;
using Moq;

namespace Mehrak.Application.Tests.Shared.Renderers;

public sealed class RosterImageReaderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Test]
    public async Task OpenAsync_OnlySharesQueuedReads_AndGivesEachCallerAnIndependentStream()
    {
        using var cancellation = new CancellationTokenSource();
        var queue = new BlockedReader(cancellation.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Repository.SetupSequence(r => r.DownloadFileToStreamAsync("icon", default))
            .Returns(() =>
            {
                started.SetResult();
                return download.Task;
            })
            .ReturnsAsync(Image(9));

        var owner = queue.Reader.OpenAsync("icon");
        var follower = queue.Reader.OpenAsync("icon");
        Assert.That(started.Task.IsCompleted, Is.False);
        await queue.ReleaseAsync();
        await started.Task.WaitAsync(Timeout);

        var later = queue.Reader.OpenAsync("icon");
        download.SetResult(Image(1, 2));

        using var copy = await follower.WaitAsync(Timeout);
        using (var original = await owner.WaitAsync(Timeout))
        {
            Assert.That(original.ReadByte(), Is.EqualTo(1));
            Assert.That(copy.ReadByte(), Is.EqualTo(1));
        }
        Assert.That(copy.ReadByte(), Is.EqualTo(2));
        using var replacement = await later.WaitAsync(Timeout);
        Assert.That(replacement.ReadByte(), Is.EqualTo(9));
        queue.Repository.Verify(r => r.DownloadFileToStreamAsync("icon", default), Times.Exactly(2));
    }

    [Test]
    public async Task OpenAsync_CancelledFollower_LeavesOtherQueuedReadersIntact()
    {
        var queue = new BlockedReader();
        queue.Repository.Setup(r => r.DownloadFileToStreamAsync("icon", default)).ReturnsAsync(Image(1));
        using var cancellation = new CancellationTokenSource();
        var owner = queue.Reader.OpenAsync("icon");
        var cancelled = queue.Reader.OpenAsync("icon", cancellation.Token);
        var follower = queue.Reader.OpenAsync("icon");

        await cancellation.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));
        await queue.ReleaseAsync();

        using var first = await owner.WaitAsync(Timeout);
        using var second = await follower.WaitAsync(Timeout);
        Assert.That(first.ReadByte(), Is.EqualTo(1));
        Assert.That(second.ReadByte(), Is.EqualTo(1));
        queue.Repository.Verify(r => r.DownloadFileToStreamAsync("icon", It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OpenAsync_OwnerCancelledInQueueOrDownloadFailed_RetriesEachFollowerSeparately(bool cancel)
    {
        var queue = new BlockedReader();
        using var cancellation = new CancellationTokenSource();
        queue.Repository.Setup(r => r.DownloadFileToStreamAsync("icon", cancellation.Token))
            .ThrowsAsync(new IOException());
        queue.Repository.SetupSequence(r => r.DownloadFileToStreamAsync("icon", default))
            .ReturnsAsync(Image(1))
            .ReturnsAsync(Image(2));

        var owner = queue.Reader.OpenAsync("icon", cancellation.Token);
        var first = queue.Reader.OpenAsync("icon");
        var second = queue.Reader.OpenAsync("icon");
        if (cancel)
        {
            await cancellation.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(() => owner.WaitAsync(Timeout));
        }

        await queue.ReleaseAsync();
        if (!cancel)
            await Assert.ThrowsAsync<IOException>(() => owner.WaitAsync(Timeout));

        using var a = await first.WaitAsync(Timeout);
        using var b = await second.WaitAsync(Timeout);
        Assert.That(new[] { a.ReadByte(), b.ReadByte() }, Is.EquivalentTo(new[] { 1, 2 }));
        queue.Repository.Verify(r => r.DownloadFileToStreamAsync("icon", cancellation.Token),
            cancel ? Times.Never() : Times.Once());
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OpenAsync_UnsupportedBuffer_DownloadsSeparately(bool derived)
    {
        var queue = new BlockedReader();
        MemoryStream source = derived ? new CustomStream() : new MemoryStream(new byte[] { 1 });
        queue.Repository.SetupSequence(r => r.DownloadFileToStreamAsync("icon", default))
            .ReturnsAsync(source)
            .ReturnsAsync(Image(2));

        var owner = queue.Reader.OpenAsync("icon");
        var follower = queue.Reader.OpenAsync("icon");
        await queue.ReleaseAsync();

        using var first = await owner.WaitAsync(Timeout);
        using var second = await follower.WaitAsync(Timeout);
        Assert.That(first, Is.SameAs(source));
        Assert.That(second.ReadByte(), Is.EqualTo(2));
    }

    private sealed class CustomStream : MemoryStream { }

    private static MemoryStream Image(params byte[] bytes)
    {
        var stream = new MemoryStream();
        stream.Write(bytes);
        stream.Position = 0;
        return stream;
    }

    private sealed class BlockedReader
    {
        private readonly TaskCompletionSource<Stream> m_Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task<Stream> m_Blocker;

        public Mock<IImageRepository> Repository { get; } = new(MockBehavior.Strict);
        public RosterImageReader Reader { get; }

        public BlockedReader(CancellationToken token = default)
        {
            Reader = new RosterImageReader(Repository.Object, maxConcurrency: 1);
            Repository.Setup(r => r.DownloadFileToStreamAsync("blocker", token)).Returns(m_Gate.Task);
            m_Blocker = Reader.OpenAsync("blocker", token);
        }

        public async Task ReleaseAsync()
        {
            m_Gate.SetResult(Stream.Null);
            using var stream = await m_Blocker.WaitAsync(Timeout);
        }
    }
}
