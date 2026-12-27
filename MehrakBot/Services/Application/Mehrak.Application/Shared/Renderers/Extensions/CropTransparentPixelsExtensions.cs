namespace Mehrak.Application.Shared.Renderers.Extensions;

using System.Runtime.InteropServices;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.Processing.Processors;
using SixLabors.ImageSharp.Processing.Processors.Transforms;


public static class CropTransparentPixelsExtensions
{
    /// <summary>
    /// Crops the image to the bounding rectangle of all non-transparent pixels.
    /// </summary>
    public static IImageProcessingContext CropTransparentPixels(this IImageProcessingContext context)
    {
        return context.ApplyProcessor(new CropTransparentPixelsProcessor());
    }
}

/// <summary>
/// Defines a processor that detects non-transparent pixels and crops the image.
/// </summary>
public class CropTransparentPixelsProcessor : IImageProcessor
{
    public IImageProcessor<TPixel> CreatePixelSpecificProcessor<TPixel>(
        Configuration configuration,
        Image<TPixel> source,
        Rectangle sourceRectangle)
        where TPixel : unmanaged, IPixel<TPixel>
    {
        return new CropTransparentPixelsProcessor<TPixel>(configuration, source, sourceRectangle);
    }
}

/// <summary>
/// The internal worker that performs the pixel inspection and cropping.
/// </summary>
public sealed class CropTransparentPixelsProcessor<TPixel> : IImageProcessor<TPixel>
    where TPixel : unmanaged, IPixel<TPixel>
{
    private readonly Configuration m_Configuration;
    private readonly Image<TPixel> m_Source;
    private readonly Rectangle m_SourceRectangle;

    public CropTransparentPixelsProcessor(Configuration configuration, Image<TPixel> source, Rectangle sourceRectangle)
    {
        m_Configuration = configuration;
        m_Source = source;
        m_SourceRectangle = sourceRectangle;
    }

    public void Execute()
    {
        var bounds = GetContentBounds(m_Source, m_SourceRectangle);

        if (bounds.IsEmpty)
            return;

        // Even a full-size crop lets ImageSharp update frame and EXIF metadata.
        var cropProcessor = new CropProcessor(bounds, m_Source.Size);
        using var cropWorker = cropProcessor.CreatePixelSpecificCloningProcessor(m_Configuration, m_Source, m_SourceRectangle);
        cropWorker.Execute();
    }

    public void Dispose()
    {
        // No resources to dispose
    }

    private static Rectangle GetContentBounds(Image<TPixel> image, Rectangle sourceRectangle)
    {
        var region = Rectangle.Intersect(sourceRectangle, image.Bounds);
        if (region.Width <= 0 || region.Height <= 0)
            return Rectangle.Empty;

        var bounds = Rectangle.Empty;
        image.ProcessPixelRows(accessor =>
        {
            var top = region.Top;
            var bottom = region.Bottom - 1;
            int left;
            while ((left = FindVisible(accessor.GetRowSpan(top).Slice(region.Left, region.Width), fromEnd: false)) < 0)
            {
                if (++top > bottom)
                    return;
            }

            while (bottom > top && FindVisible(accessor.GetRowSpan(bottom).Slice(region.Left, region.Width), fromEnd: false) < 0)
                bottom--;

            // Only pixels outside the known horizontal bounds can widen the crop.
            var right = left;
            for (var y = top; y <= bottom; y++)
            {
                var row = accessor.GetRowSpan(y).Slice(region.Left, region.Width);
                var first = FindVisible(row[..left], fromEnd: false);
                if (first >= 0)
                    left = first;
                var last = FindVisible(row[(right + 1)..], fromEnd: true);
                if (last >= 0)
                    right += last + 1;
                if (left == 0 && right == region.Width - 1)
                    break;
            }

            bounds = new Rectangle(region.Left + left, top, right - left + 1, bottom - top + 1);
        });

        return bounds;
    }

    private static int FindVisible(ReadOnlySpan<TPixel> row, bool fromEnd)
    {
        // Little-endian RGBA/BGRA stores alpha in the high byte. Search packed pixels
        // using vectorized span operations, ignoring RGB for all alpha values <= 51.
        if (BitConverter.IsLittleEndian && (typeof(TPixel) == typeof(Rgba32) || typeof(TPixel) == typeof(Bgra32)))
        {
            const uint maxTransparent = 0x33FFFFFF;
            var pixels = MemoryMarshal.Cast<TPixel, uint>(row);
            return fromEnd
                ? pixels.LastIndexOfAnyExceptInRange(0u, maxTransparent)
                : pixels.IndexOfAnyExceptInRange(0u, maxTransparent);
        }

        for (var i = 0; i < row.Length; i++)
        {
            var x = fromEnd ? row.Length - 1 - i : i;
            if (row[x].ToScaledVector4().W > 0.2f)
                return x;
        }

        return -1;
    }
}
