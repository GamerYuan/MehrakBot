using Mehrak.Application.Shared.Renderers;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Tests.Shared.Renderers;

public sealed class StockImageCacheTests
{
    [Test]
    public async Task LoadAsync_ReusesPreparedPixelsAcrossRequestsButIsolatesMutationAndDisposal()
    {
        var cache = new StockImageCache(2, 4);
        using var second = new DisposableBag();
        var calls = 0;
        void Prepare(Image<Rgba32> image)
        {
            calls++;
            image[0, 0] = new Rgba32(42, 0, 0);
        }

        Image<Rgba32> copy;
        using (var first = new DisposableBag())
        {
            var original = await LoadAsync(cache, first, prepare: Prepare);
            original[0, 0] = default;
            copy = await LoadAsync(cache, second, prepare: Prepare);
        }

        Assert.That(copy[0, 0].R, Is.EqualTo(42));
        copy[0, 0] = default;
        var later = await LoadAsync(cache, second, prepare: Prepare);
        Assert.That(later[0, 0].R, Is.EqualTo(42));
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task LoadAsync_DistinguishesContentScaleAndFlip()
    {
        var cache = new StockImageCache(4, 64);
        using var bag = new DisposableBag();
        var calls = 0;
        void Prepare(Image<Rgba32> image) => image[0, 0] = new Rgba32(image[0, 0].R, (byte)++calls, 0);

        for (var i = 0; i < 2; i++)
        {
            var original = await LoadAsync(cache, bag, prepare: Prepare);
            var changed = await LoadAsync(cache, bag, red: 7, prepare: Prepare);
            var scaled = await LoadAsync(cache, bag, scale: 2f, prepare: Prepare);
            var flipped = await LoadAsync(cache, bag, scale: 2f, flip: true, prepare: Prepare);
            Assert.That(changed[0, 0].R, Is.EqualTo(7));
            Assert.That(new[] { original[0, 0].G, changed[0, 0].G, scaled[0, 0].G, flipped[0, 0].G },
                Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        }
    }

    [Test]
    public async Task LoadAsync_OversizedImageIsPreparedForEveryRequest()
    {
        var cache = new StockImageCache(2, 3);
        using var bag = new DisposableBag();
        var calls = 0;
        for (var i = 0; i < 2; i++)
            await LoadAsync(cache, bag, prepare: _ => calls++);
        Assert.That(calls, Is.EqualTo(2));
    }

    [Test]
    public async Task LoadAsync_EvictionLeavesOutstandingImagesUsable()
    {
        var cache = new StockImageCache(1, 4);
        using var bag = new DisposableBag();
        var calls = 0;
        var first = await LoadAsync(cache, bag, prepare: _ => calls++);
        await LoadAsync(cache, bag, red: 7);
        await LoadAsync(cache, bag, prepare: _ => calls++);
        Assert.That(calls, Is.EqualTo(2));
        Assert.That(first[0, 0].R, Is.EqualTo(1));
    }

    [Test]
    public async Task LoadAsync_ConcurrentEvictionsNeverMixPixels()
    {
        var cache = new StockImageCache(2, 4);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readers = Enumerable.Range(0, 8).Select(async lane =>
        {
            await start.Task;
            for (var i = 0; i < 12; i++)
            {
                var red = (byte)((lane + i) % 4 + 1);
                using var bag = new DisposableBag();
                var image = await LoadAsync(cache, bag, red);
                image[0, 0] = default;
                await Task.Yield();
                Assert.That(image[1, 1].R, Is.EqualTo(red));
            }
        }).ToArray();
        start.SetResult();
        await Task.WhenAll(readers);
    }

    [Test]
    public async Task LoadAsync_ReusedLargerBufferReturnsOnlyTheSmallerImage()
    {
        var cache = new StockImageCache(1, 4);
        using var bag = new DisposableBag();
        await LoadAsync(cache, bag);
        using var source = new Image<Rgba32>(1, 1, new Rgba32(15, 23, 42));
        using var stream = new MemoryStream();
        source.SaveAsPng(stream);
        stream.Position = 0;
        await cache.LoadAsync(stream, bag, default);
        stream.Position = 0;
        var hit = await cache.LoadAsync(stream, bag, default, prepare: _ => Assert.Fail("Expected cached pixels"));
        Assert.That(hit.Size, Is.EqualTo(source.Size));
        Assert.That(hit[0, 0], Is.EqualTo(source[0, 0]));
    }

    [Test]
    public async Task LoadAsync_CancelledHitThrows()
    {
        var cache = new StockImageCache(1, 4);
        using var bag = new DisposableBag();
        await LoadAsync(cache, bag);
        await Assert.CatchAsync<OperationCanceledException>(() => LoadAsync(cache, bag, token: new(true)));
    }

    [Test]
    public async Task LoadAsync_FailedPreparationDoesNotPublishPartialPixels()
    {
        var cache = new StockImageCache(1, 4);
        using var bag = new DisposableBag();
        await Assert.ThrowsAsync<InvalidOperationException>(() => LoadAsync(cache, bag, prepare: image =>
        {
            image[0, 0] = default;
            throw new InvalidOperationException();
        }));
        var retry = await LoadAsync(cache, bag);
        Assert.That(retry[0, 0].R, Is.EqualTo(1));
    }

    private static async Task<Image<Rgba32>> LoadAsync(StockImageCache cache, DisposableBag bag, byte red = 1,
        float? scale = null, bool flip = false, Action<Image<Rgba32>>? prepare = null, CancellationToken token = default)
    {
        using var image = new Image<Rgba32>(2, 2, new Rgba32(red, 0, 0));
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        stream.Position = 0;
        return await cache.LoadAsync(stream, bag, token, scale, flip, prepare);
    }
}
