using Mehrak.Application.Hsr.Character;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Tests.Hsr.Character;

[Parallelizable(ParallelScope.All)]
public class StockPanelCacheTests
{
    private static readonly Rgba32 Marker = new(12, 34, 56, 78);

    [TestCase(3, 3, 1, 0, 0, 0)]
    [TestCase(3, 3, 0, 1, 0, 0)]
    [TestCase(2, 3, 0, 0, 0, 0)]
    [TestCase(3, 2, 0, 0, 0, 0)]
    [TestCase(3, 3, 0, 0, -1, 0)]
    [TestCase(3, 3, 0, 0, 0, 1)]
    public async Task DrawAsync_ChangedInput_Redraws(int width, int portraitWidth, byte alpha, byte portraitAlpha,
        int x, int y)
    {
        var cache = new StockPanelCache();
        using var original = new Image<Rgba32>(3, 2);
        using var originalPortrait = new Image<Rgba32>(3, 2);
        await cache.DrawAsync(original, originalPortrait, default, () => original[0, 0] = Marker);

        // Keep the byte count identical even when the shape changes.
        using var background = new Image<Rgba32>(width, 6 / width);
        using var portrait = new Image<Rgba32>(portraitWidth, 6 / portraitWidth);
        background[width - 1, background.Height - 1] = new Rgba32(0, 0, 0, alpha);
        portrait[portraitWidth - 1, portrait.Height - 1] = new Rgba32(0, 0, 0, portraitAlpha);
        var drawn = false;
        await cache.DrawAsync(background, portrait, new Point(x, y), () => drawn = true);
        Assert.That(drawn, Is.True);
    }

    [Test]
    public async Task DrawAsync_LaterEditsToMissOrHit_DoNotChangeCachedPixels()
    {
        var cache = new StockPanelCache();
        using var portrait = new Image<Rgba32>(1, 1);
        using var first = new Image<Rgba32>(2, 2);
        await cache.DrawAsync(first, portrait, default, () => first[1, 1] = Marker);
        first[1, 1] = default;

        for (var i = 0; i < 2; i++)
        {
            using var background = new Image<Rgba32>(2, 2);
            await cache.DrawAsync(background, portrait, default, () => Assert.Fail("Expected a cached panel"));
            Assert.That(background[1, 1], Is.EqualTo(Marker));
            background[1, 1] = default;
        }
    }

    [Test]
    public async Task DrawAsync_ReusesFourPanelsAndEvictsOldestOnFifth()
    {
        var cache = new StockPanelCache();
        using var portrait = new Image<Rgba32>(1, 1);
        var draws = new List<int>();
        foreach (var x in new[] { 1, 2, 3, 4, 1, 2, 3, 4, 5, 2, 3, 4, 5, 1 })
        {
            using var background = new Image<Rgba32>(1, 1);
            var expected = new Rgba32((byte)x, 0, 0);
            await cache.DrawAsync(background, portrait, new Point(x, 0), () =>
            {
                draws.Add(x);
                background[0, 0] = expected;
            });
            Assert.That(background[0, 0], Is.EqualTo(expected));
        }

        Assert.That(draws, Is.EqualTo(new[] { 1, 2, 3, 4, 5, 1 }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task DrawAsync_ConcurrentRequest_WaitsAndRetriesOnlyOnFailure(bool fail)
    {
        var cache = new StockPanelCache();
        using var portrait = new Image<Rgba32>(1, 1);
        using var first = new Image<Rgba32>(1, 1);
        using var second = new Image<Rgba32>(1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        var owner = Task.Run(() => cache.DrawAsync(first, portrait, default, () =>
        {
            started.SetResult();
            if (!release.Wait(timeout)) throw new TimeoutException();
            if (fail) throw new InvalidOperationException();
            first[0, 0] = Marker;
        }));

        var retried = false;
        Task waiter;
        try
        {
            await started.Task.WaitAsync(timeout);
            waiter = cache.DrawAsync(second, portrait, default, () =>
            {
                retried = true;
                second[0, 0] = Marker;
            });
            Assert.That(waiter.IsCompleted, Is.False);
        }
        finally
        {
            release.Set();
        }

        if (fail)
            await Assert.ThrowsAsync<InvalidOperationException>(() => owner);
        else
            await owner;
        await waiter.WaitAsync(timeout);
        Assert.That(retried, Is.EqualTo(fail));
        Assert.That(second[0, 0], Is.EqualTo(Marker));
    }
}
