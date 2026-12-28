using Mehrak.Application.Hsr.Character;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Domain.Image;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Tests.Hsr.Character;

public sealed class HsrCharacterArtworkTests
{
    [Test]
    public async Task QueuedIcons_ShareTheDownloadButRemainIndependentlyMutable()
    {
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var png = new MemoryStream();
        using var source = new Image<Rgba32>(1, 1, new Rgba32(10, 20, 30));
        await source.SaveAsPngAsync(png);
        var bytes = png.ToArray();
        Stream Open() => new MemoryStream(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);

        repository.Setup(x => x.DownloadFileToStreamAsync("busy", default)).Returns(async () =>
        {
            await release.Task;
            return Open();
        });
        repository.Setup(x => x.DownloadFileToStreamAsync("skill", default)).Returns(() => Task.FromResult(Open()));

        var renderer = new TestRenderer(repository.Object);
        using var firstBag = new DisposableBag();
        using var secondBag = new DisposableBag();
        var busy = Enumerable.Range(0, 32).Select(_ => renderer.LoadAsync("busy", firstBag)).ToArray();
        var first = renderer.LoadAsync("skill", firstBag);
        var second = renderer.LoadAsync("skill", secondBag);
        release.SetResult();
        await Task.WhenAll(busy.Append(first).Append(second)).WaitAsync(TimeSpan.FromSeconds(10));
        repository.Verify(x => x.DownloadFileToStreamAsync("skill", default), Times.Once);

        (await first)[0, 0] = default;
        firstBag.Dispose();
        Assert.That((await second)[0, 0], Is.EqualTo(source[0, 0]));
        await renderer.LoadAsync("skill", secondBag);
        repository.Verify(x => x.DownloadFileToStreamAsync("skill", default), Times.Exactly(2));
    }

    private sealed class TestRenderer(IImageRepository repository)
        : HsrCharacterCardService(repository, Mock.Of<IServiceScopeFactory>(),
            NullLogger<HsrCharacterCardService>.Instance, Mock.Of<IApplicationMetrics>())
    {
        public Task<Image<Rgba32>> LoadAsync(string name, DisposableBag bag) =>
            LoadImageFromRepositoryAsync<Rgba32>(name, bag);
    }
}
