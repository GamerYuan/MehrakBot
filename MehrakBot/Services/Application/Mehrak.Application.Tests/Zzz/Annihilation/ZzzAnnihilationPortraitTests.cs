using Mehrak.Application.Zzz.Annihilation;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Tests.Zzz.Annihilation;

public sealed class ZzzAnnihilationPortraitTests
{
    [TestCase("S", "BC8F60")]
    [TestCase("A", "7651B3")]
    [TestCase("", "33363C")]
    [TestCase(null, "33363C")]
    [TestCase("unknown", "33363C")]
    public void DrawPortrait_ShowsRarityWithoutLevelOrMindscape(string? rarity, string hex)
    {
        using var portrait = new Image<Rgba32>(150, 180);
        portrait[75, 90] = Color.White.ToPixel<Rgba32>();
        using var card = new Image<Rgba32>(150, 180);
        card.Mutate(ctx => ctx.Paint(canvas =>
            ZzzAnnihilationCardService.DrawPortrait(canvas, portrait, card.Bounds, rarity)));

        var background = Color.ParseHex(hex).ToPixel<Rgba32>();
        Assert.That(card[75, 90], Is.EqualTo(portrait[75, 90]));
        Assert.That(card[75, 165], Is.EqualTo(background));
        Assert.That(card[130, 125], Is.EqualTo(background));
    }
}
