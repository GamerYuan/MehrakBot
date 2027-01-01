using Mehrak.Application.Shared.Renderers.Extensions;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Tests.Shared.Renderers;

public sealed class CropTransparentPixelsTests
{
    [Test]
    public void Crop_MatchesFullScanAcrossFormatsAndRegions()
    {
        using var image = new Image<Rgba32>(67, 19, new Rgba32(255, 255, 255, 51));
        image[0, 0] = new Rgba32(0, 0, 0, 52);
        image[66, 18] = new Rgba32(255, 0, 0, 255);
        image[28, 3] = new Rgba32(0, 0, 0, 52);
        image[9, 8] = new Rgba32(0, 255, 0, 255);
        image[60, 8] = new Rgba32(0, 0, 255, 255);
        image[45, 15] = new Rgba32(0, 0, 0, 52);
        image.Frames.CreateFrame(new Rgba32(40, 80, 120, 255));

        Rectangle[] regions =
        [
            image.Bounds, new(1, 1, 65, 17), new(-3, -2, 64, 18), new(28, 3, 1, 1),
            new(5, 1, 60, 1), new(80, 20, 10, 10)
        ];
        foreach (var region in regions)
        {
            AssertMatchesFullScan<Rgba32>(image, region);
            AssertMatchesFullScan<Bgra32>(image, region);
            AssertMatchesFullScan<Rgba64>(image, region);
            AssertMatchesFullScan<Rgb24>(image, region);
        }
    }

    [Test]
    public void Crop_FullBounds_UpdatesExifDimensionsAndPreservesOrientation()
    {
        using var image = new Image<Rgba32>(67, 19, new Rgba32(255, 255, 255, 255));
        image.Metadata.ExifProfile = new ExifProfile();
        image.Metadata.ExifProfile.SetValue(ExifTag.Orientation, (ushort)6);
        image.Metadata.ExifProfile.SetValue(ExifTag.PixelXDimension, 88);
        image.Metadata.ExifProfile.SetValue(ExifTag.PixelYDimension, 12);

        image.Mutate(c => c.CropTransparentPixels());

        Assert.That(image.Metadata.ExifProfile.TryGetValue(ExifTag.PixelXDimension, out var width), Is.True);
        Assert.That(image.Metadata.ExifProfile.TryGetValue(ExifTag.PixelYDimension, out var height), Is.True);
        Assert.That(image.Metadata.ExifProfile.TryGetValue(ExifTag.Orientation, out var orientation), Is.True);
        Assert.That((int)width!.Value, Is.EqualTo(67));
        Assert.That((int)height!.Value, Is.EqualTo(19));
        Assert.That(orientation!.Value, Is.EqualTo(6));
    }

    private static void AssertMatchesFullScan<TPixel>(Image<Rgba32> source, Rectangle region)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        using var actual = source.CloneAs<TPixel>();
        using var expected = actual.Clone();
        var clipped = Rectangle.Intersect(expected.Bounds, region);
        var bounds = Rectangle.Empty;
        for (var y = clipped.Top; y < clipped.Bottom; y++)
        {
            for (var x = clipped.Left; x < clipped.Right; x++)
            {
                if (expected[x, y].ToScaledVector4().W > 0.2f)
                {
                    var point = new Rectangle(x, y, 1, 1);
                    bounds = bounds.IsEmpty ? point : Rectangle.Union(bounds, point);
                }
            }
        }

        if (!bounds.IsEmpty)
            expected.Mutate(c => c.Crop(bounds));
        actual.Mutate(c => c.ApplyProcessor(new CropTransparentPixelsProcessor(), region));

        Assert.That(actual.Size, Is.EqualTo(expected.Size));
        Assert.That(actual.Frames.Count, Is.EqualTo(expected.Frames.Count));
        for (var i = 0; i < expected.Frames.Count; i++)
        {
            var pixels = new TPixel[expected.Width * expected.Height];
            var reference = new TPixel[pixels.Length];
            expected.Frames[i].CopyPixelDataTo(reference);
            actual.Frames[i].CopyPixelDataTo(pixels);
            Assert.That(pixels, Is.EqualTo(reference));
        }
    }
}
