using System.Text.Json;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Zenkov;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging.Abstractions;
using SixLabors.ImageSharp;

namespace Mehrak.Application.Tests.Zzz.Zenkov;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ZzzZenkovCardServiceTests
{
    private ZzzZenkovCardService m_Service = null!;

    [SetUp]
    public async Task Setup()
    {
        m_Service = new ZzzZenkovCardService(S3TestHelper.Instance.ImageRepository,
            NullLogger<ZzzZenkovCardService>.Instance, CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [TestCase(1)]
    [TestCase(2)]
    public async Task GetCardAsync_ShouldMatchGoldenImage(int fixture)
    {
        await using var card = await RenderAsync(await LoadAsync(fixture));
        await using var golden = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets", $"Zenkov_GoldenImage_{fixture}.jpg"));

        Assert.That(card, IsImage.PerceptuallyEquivalentTo(golden));
    }

    [Test]
    public async Task GetCardAsync_ExtraMapAndOverflowRowsExpandCard()
    {
        var data = await LoadAsync(1);
        var goods = data.Goods!;
        var medals = data.Medals!;
        // Reuse the seeded icons to exercise row wrapping without requiring a full collection.
        var fullRows = data with
        {
            Goods = new(Enumerable.Repeat(goods.Items[0], 14).ToList(), 14, 15),
            Medals = new(Enumerable.Repeat(medals.Items[0], 6).ToList(), 6, 7)
        };
        var expanded = fullRows with
        {
            Maps = [.. data.Maps, data.Maps[0] with { Name = "Extra Map" }],
            Goods = new([.. fullRows.Goods.Items, goods.Items[1]], 15, 15),
            Medals = new([.. fullRows.Medals.Items, medals.Items[0]], 7, 7)
        };

        await using var original = await RenderAsync(fullRows);
        await using var larger = await RenderAsync(expanded);
        var before = await Image.IdentifyAsync(original);
        var after = await Image.IdentifyAsync(larger);
        Assert.That(after.Width, Is.EqualTo(before.Width));
        Assert.That(after.Height, Is.EqualTo(before.Height + 58 + 84 + 72));
    }

    [Explicit]
    [TestCase(1)]
    [TestCase(2)]
    public async Task GenerateGoldenImage(int fixture)
    {
        await using var card = await RenderAsync(await LoadAsync(fixture));
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Output"));
        await using var output = File.Create(Path.Combine(directory.FullName, $"Zenkov_GoldenImage_{fixture}.jpg"));
        await card.CopyToAsync(output);
    }

    private static async Task<ZenkovCardData> LoadAsync(int fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz", $"Zenkov_TestData_{fixture}.json");
        var data = JsonSerializer.Deserialize<ZzzZenkovData>(await File.ReadAllTextAsync(path));
        Assert.That(data, Is.Not.Null);
        return ZenkovCardData.From(data);
    }

    private Task<Stream> RenderAsync(ZenkovCardData data) =>
        m_Service.GetCardAsync(new BaseCardGenerationContext<ZenkovCardData>(1, data,
            new GameProfileDto { Nickname = "Proxy", GameUid = "0000000000", Level = 60 }));
}
