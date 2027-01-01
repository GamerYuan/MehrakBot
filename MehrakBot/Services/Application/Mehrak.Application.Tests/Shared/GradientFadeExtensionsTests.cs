using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Shared.Utility;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Tests.Shared;

[TestFixture]
public class GradientFadeExtensionsTests
{
    [Test]
    public void FractionalFade_UsesResizedWidthAndEachRowsOriginalAlpha()
    {
        using var image = new Image<Rgba32>(8, 2, new Rgba32(10, 20, 30, 160));
        for (var x = 0; x < image.Width; x++)
        {
            image[x, 1] = new Rgba32(40, 50, 60, 64);
        }

        image.Mutate(ctx => ctx.Crop(new Rectangle(0, 0, 4, 2)).ApplyGradientFade(0.6f));

        // The last column retains (1/2)^5 of its original alpha.
        for (var x = 0; x < image.Width; x++)
        {
            Assert.That(image[x, 0], Is.EqualTo(new Rgba32(10, 20, 30, x == 3 ? (byte)5 : (byte)160)));
            Assert.That(image[x, 1], Is.EqualTo(new Rgba32(40, 50, 60, x == 3 ? (byte)2 : (byte)64)));
        }
    }

    [TestCase(1, 3, new byte[] { 192, 192, 24, 0 })]
    [TestCase(-2, 2, new byte[] { 24, 3, 0, 0 })]
    [TestCase(1, 5, new byte[] { 192, 192, 81, 24 })]
    [TestCase(-3, -1, new byte[] { 0, 0, 0, 0 })]
    [TestCase(2, 2, new byte[] { 192, 192, 192, 192 })]
    [TestCase(3, 1, new byte[] { 192, 192, 192, 192 })]
    public void PixelFade_PreservesOriginalCurveWhenClipped(int start, int end, byte[] expected)
    {
        using var image = new Image<Rgba32>(4, 1, new Rgba32(11, 22, 33, 192));

        image.Mutate(ctx => ctx.ApplyGradientFade(start, end, EasingType.InCubic));

        for (var x = 0; x < image.Width; x++)
        {
            Assert.That(image[x, 0], Is.EqualTo(new Rgba32(11, 22, 33, expected[x])));
        }
    }
}
