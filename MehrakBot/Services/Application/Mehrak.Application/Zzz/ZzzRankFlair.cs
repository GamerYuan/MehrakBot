using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Renderers.Extensions;
using Mehrak.Domain.Image.Models;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Zzz;

internal static class ZzzRankFlair
{
    private static readonly int[] UpperBounds = [199, 299, 599, 2099, int.MaxValue];
    public static readonly string[] ImageNames = Enumerable.Range(1, UpperBounds.Length)
        .Select(i => string.Format(FileNameFormat.Zzz.RankBackgroundName, i)).ToArray();

    private static readonly DrawingOptions RankIconTextDrawingOptions = new()
    {
        GraphicsOptions = new GraphicsOptions
        {
            AlphaCompositionMode = PixelAlphaCompositionMode.Xor
        }
    };

    public static string ImageName(int hundredths) =>
        ImageNames[Array.FindIndex(UpperBounds, limit => hundredths <= limit)];

    public static void Draw(DrawingCanvas canvas, Point location, Image image, string text, FontDefinitions fonts)
    {
        var bounds = new RectangleF(location.X, location.Y, image.Width, image.Height);
        _ = LayerBoundsUtility.SaveLayer(canvas, bounds);
        canvas.DrawImage(image, image.Bounds, bounds, KnownResamplers.Bicubic);

        var size = TextMeasurer.MeasureBounds(text, new TextOptions(fonts.Small));
        _ = canvas.Save(RankIconTextDrawingOptions);
        canvas.DrawText(new RichTextOptions(size.Width <= 80 ? fonts.Small : fonts.Tiny)
        {
            Origin = new PointF(location.X + 8, location.Y + 12)
        }, text, Brushes.Solid(Color.White), null);
        canvas.Restore();
        canvas.Restore();
    }
}
