using Mehrak.Domain.Shared.Utility;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Shared.Utility;

public static class GradientFadeExtensions
{
    /// <summary>
    /// Applies a horizontal gradient fade starting at a fractional position of the image width.
    /// Pixels from <paramref name="fadeStart"/> (0..1) to the right edge fade out.
    /// </summary>
    public static IImageProcessingContext ApplyGradientFade(this IImageProcessingContext context,
        float fadeStart = 0.75f, EasingType easing = EasingType.InQuint)
    {
        var width = context.GetCurrentSize().Width;
        var start = (int)(width * fadeStart);
        if (start < 0)
        {
            // Preserve the original out-of-range failure in the row processor.
            return context.ProcessPixelRowsAsVector4(_ => throw new IndexOutOfRangeException());
        }

        return context.ApplyGradientFade(start, width, easing);
    }

    /// <summary>
    /// Applies a horizontal gradient fade between two pixel X-coordinates.
    /// Pixels before <paramref name="fadeStart"/> are unchanged.
    /// Pixels in [<paramref name="fadeStart"/>, <paramref name="fadeEnd"/>) fade out.
    /// Pixels at/after <paramref name="fadeEnd"/> are fully transparent.
    /// </summary>
    public static IImageProcessingContext ApplyGradientFade(this IImageProcessingContext context,
        int fadeStart, int fadeEnd, EasingType easing = EasingType.None)
    {
        var width = context.GetCurrentSize().Width;
        var fadeWidth = fadeEnd - fadeStart;
        var start = Math.Max(0, fadeStart);
        var end = Math.Min(fadeEnd, width);
        var factors = new float[fadeWidth > 0 && end > start ? end - start : 0];
        for (var i = 0; i < factors.Length; i++)
        {
            var t = 1f - (float)(start + i - fadeStart) / fadeWidth;
            factors[i] = Easing.Evaluate(easing, t);
        }

        return context.ProcessPixelRowsAsVector4(row =>
        {
            if (fadeWidth <= 0) return;

            for (var i = 0; i < factors.Length; i++)
            {
                row[start + i].W *= factors[i];
            }

            for (var x = Math.Max(0, fadeEnd); x < row.Length; x++)
            {
                row[x].W = 0;
            }
        });
    }
}
