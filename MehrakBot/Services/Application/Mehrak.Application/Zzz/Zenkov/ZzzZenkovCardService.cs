using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Image;
using Mehrak.Domain.User.Abstractions;
using Mehrak.GameApi.Zzz.Types;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Zzz.Zenkov;

internal sealed class ZzzZenkovCardService(
    IImageRepository imageRepository,
    ILogger<ZzzZenkovCardService> logger,
    IApplicationMetrics metrics)
    : CardServiceBase<ZenkovCardData>("Zzz Enigma of the Labyrinth", imageRepository, logger, metrics,
        LoadFonts("Assets/Fonts/zzz.ttf", titleSize: 48, normalSize: 34, mediumSize: 25, smallSize: 21, tinySize: 17),
        maxArtworkDownloads: 16)
{
    private const int Width = 1280;
    private const int Margin = 32;
    private const int MapTop = 426;
    private const int RowHeight = 58;
    private const int Columns = 14;
    private const int TilePitch = 84;
    private const int MedalsPerRow = 6;
    private static readonly Color Ink = Color.ParseHex("101114");
    private static readonly Color Panel = Color.ParseHex("232529");
    private static readonly Color Inset = Color.ParseHex("32353B");
    private static readonly Color Muted = Color.ParseHex("B6BBC5");
    private static readonly Color Accent = Color.ParseHex("E0FF40");
    private static readonly Color Blue = Color.ParseHex("73E1FF");

    public override Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    private static int CollectionTop(ZenkovCardData data) => MapTop +
        (data.Maps.Count == 0 ? 0 : 80 + data.Maps.Count * RowHeight);

    private static int CollectionHeader(ZenkovCardData data) =>
        94 + Math.Max(0, (data.Medals?.Items.Count ?? 0) - 1) / MedalsPerRow * 72;

    protected override Image<Rgba32> CreateBackground(ICardGenerationContext<ZenkovCardData> context)
    {
        var data = context.Data;
        var rows = ((data.Goods?.Items.Count ?? 0) + Columns - 1) / Columns;
        var height = CollectionTop(data) + 60;
        if (data.Goods != null || data.Medals != null)
            height += CollectionHeader(data) + rows * TilePitch + 16;
        return new Image<Rgba32>(Width, height, Ink.ToPixel<Rgba32>());
    }

    public override async Task RenderCardAsync(Image<Rgba32> background,
        ICardGenerationContext<ZenkovCardData> context, DisposableBag disposables,
        CancellationToken cancellationToken = default)
    {
        var data = context.Data;
        var images = new Dictionary<string, Image>();
        var flairs = data.Maps.Where(map => map.IsPercent && map.Rank > 0)
            .Select(map => ZzzRankFlair.ImageName(map.Rank));
        foreach (var batch in data.Images().Select(image => image.Name).Concat(flairs).Distinct().Chunk(8))
        {
            var loaded = await Task.WhenAll(batch.Select(name =>
                LoadImageFromRepositoryAsync(name, disposables, cancellationToken)));
            for (var i = 0; i < batch.Length; i++)
                images.Add(batch[i], loaded[i]);
        }

        background.Mutate(ctx => ctx.Paint(canvas =>
        {
            var profile = context.GameProfile;
            for (var i = 0; i < 3; i++)
            {
                var x = Margin + 19 * i;
                canvas.Fill(Brushes.Solid(Accent), new Polygon(new LinearLineSegment(
                    new PointF(x + 14, 36), new PointF(x + 27, 36), new PointF(x + 13, 76), new PointF(x, 76))));
            }
            Text(canvas, "Enigma of the Labyrinth", Fonts.Title, 112, 55, maxWidth: 748);
            Text(canvas, $"{profile.Nickname} · IK {profile.Level}", Fonts.Medium, Width - Margin, 40,
                alignment: HorizontalAlignment.Right, maxWidth: 360);
            Text(canvas, profile.GameUid, Fonts.Small, Width - Margin, 74, Muted, HorizontalAlignment.Right);

            DrawCommissions(canvas, data);
            DrawTotals(canvas, data);
            if (data.Maps.Count > 0)
                DrawMaps(canvas, data.Maps, images);
            if (data.Goods != null || data.Medals != null)
                DrawCollection(canvas, data, images, CollectionTop(data), background.Height - 60);

            canvas.DrawAttribution(new RichTextOptions(Fonts.Tiny)
            {
                Origin = new PointF(Width - Margin, background.Height - 12),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextAlignment = TextAlignment.End
            });
        }));
    }

    private void DrawCommissions(DrawingCanvas canvas, ZenkovCardData data)
    {
        Box(canvas, Margin, 108, 670, 178, Panel);
        if (data.Season is { } season)
        {
            Box(canvas, Margin, 108, 164, 178, Accent);
            Text(canvas, $"Season {season.Id}", Fonts.Small, 114, 140, Ink, HorizontalAlignment.Center);
            Text(canvas, season.Level.ToString(), Fonts.Title.Family.CreateFont(82), 114, 200, Ink,
                HorizontalAlignment.Center, 148);
            Text(canvas, "Level", Fonts.Small, 114, 257, Ink, HorizontalAlignment.Center);
            Text(canvas, "Season Commissions", Fonts.Small, 222, 144, Muted);
            Text(canvas, $"{season.RefreshTime / TimeSpan.SecondsPerDay}d left", Fonts.Small, 676, 144, Muted, HorizontalAlignment.Right);
            Text(canvas, $"Phase {season.Phase}", Fonts.Normal, 222, 196, Accent);
            if (season.Quest is { } quest)
                Text(canvas, $"{quest.Current} / {quest.Max}", Fonts.Normal, 676, 196, alignment: HorizontalAlignment.Right);
            if (season.Coin is { } coin)
            {
                Text(canvas, "Acquisition Limit", Fonts.Small, 222, 250, Muted);
                Text(canvas, $"{coin.Current} / {coin.Max}", Fonts.Small, 676, 250, alignment: HorizontalAlignment.Right);
            }
        }
        else
            Text(canvas, "No season records", Fonts.Medium, 367, 197, Muted, HorizontalAlignment.Center);

        Box(canvas, 718, 108, 530, 178, Panel);
        Text(canvas, "Weekly Commissions", Fonts.Small, 744, 144, Muted);
        if (data.Duty is not { } duty)
        {
            Text(canvas, "No weekly records", Fonts.Medium, 744, 207, Muted);
            return;
        }
        Text(canvas, $"{data.WeeklyHours / 24}d {data.WeeklyHours % 24}h left", Fonts.Small,
            1222, 144, Muted, HorizontalAlignment.Right);
        Text(canvas, $"{duty.Current} / {duty.Max}", Fonts.Normal, 744, 196, Accent);
        Box(canvas, 744, 242, 478, 14, Inset, 7);
        var fill = duty.Max > 0 ? (int)(478 * Math.Clamp((double)duty.Current / duty.Max, 0, 1)) : 0;
        if (fill > 0)
            Box(canvas, 744, 242, fill, 14, Accent, Math.Min(7, fill / 2f));
    }

    private void DrawTotals(DrawingCanvas canvas, ZenkovCardData data)
    {
        Box(canvas, Margin, 302, Width - 2 * Margin, 108, Panel);
        DrawMetric(235, "Total Extracted", data.TotalExtracted);
        DrawMetric(640, "Z-Rank Valuables", data.Valuables);
        DrawMetric(1045, "Million Evacuations", data.MillionEvacuations);
        foreach (var x in new[] { 437, 842 })
            canvas.Fill(Brushes.Solid(Inset), new Rectangle(x, 326, 2, 60));

        void DrawMetric(int x, string label, string? value)
        {
            Text(canvas, label, Fonts.Small, x, 331, Muted, HorizontalAlignment.Center);
            Text(canvas, string.IsNullOrWhiteSpace(value) ? "-" : value, Fonts.Normal, x, 373,
                alignment: HorizontalAlignment.Center, maxWidth: 360);
        }
    }

    private void DrawMaps(DrawingCanvas canvas, List<ZenkovMap> maps, IReadOnlyDictionary<string, Image> images)
    {
        Box(canvas, Margin, MapTop, Width - Margin * 2, 64 + maps.Count * RowHeight, Panel);
        Text(canvas, "High-Risk Map", Fonts.Small, 58, MapTop + 32, Muted);
        Text(canvas, "Evacuation Rate", Fonts.Small, 606, MapTop + 32, Muted, HorizontalAlignment.Center);
        Text(canvas, "Max Extracted", Fonts.Small, 865, MapTop + 32, Muted, HorizontalAlignment.Center);
        Text(canvas, "Highest Rank", Fonts.Small, 1120, MapTop + 32, Muted, HorizontalAlignment.Center);
        for (var i = 0; i < maps.Count; i++)
        {
            var map = maps[i];
            var y = MapTop + 59 + i * RowHeight;
            canvas.Fill(Brushes.Solid(Inset), new Rectangle(58, y, 1164, 2));
            y += RowHeight / 2;
            Text(canvas, map.Name, Fonts.Medium, 58, y, maxWidth: 419);
            var rate = map.HighRiskUnlocked && map.Challenged ? Percent(map.EvacuationRate) : "-";
            Text(canvas, rate, Fonts.Medium, 606, y, alignment: HorizontalAlignment.Center);
            Text(canvas, string.IsNullOrWhiteSpace(map.MaxExtracted) ? "-" : map.MaxExtracted,
                Fonts.Medium, 865, y, alignment: HorizontalAlignment.Center);
            if (map.IsPercent && map.Rank > 0)
            {
                var flair = images[ZzzRankFlair.ImageName(map.Rank)];
                var location = new Point(1120 - flair.Width / 2, y - flair.Height / 2);
                ZzzRankFlair.Draw(canvas, location, flair, Rank(map), Fonts);
            }
            else
                Text(canvas, Rank(map), Fonts.Small, 1120, y, Blue, HorizontalAlignment.Center, 136);
        }
    }

    private static string Percent(int hundredths) => FormattableString.Invariant($"{hundredths / 100m:0.##}%");

    internal static string Rank(ZenkovMap map) => map switch
    {
        { Rank: <= 0 } => "-",
        { IsPercent: false } => $"#{map.Rank}",
        { Rank: > 5000 } => "50%+",
        _ => FormattableString.Invariant($"{map.Rank / 100m:F2}%")
    };

    private void DrawCollection(DrawingCanvas canvas, ZenkovCardData data, Dictionary<string, Image> images,
        int top, int bottom)
    {
        Box(canvas, Margin, top, Width - Margin * 2, bottom - top, Panel);
        Text(canvas, "Rare Collection", Fonts.Medium, 56, top + 34);
        if (data.Medals is { } medals)
        {
            var badgeLeft = 1226 - 72 * Math.Min(medals.Items.Count, MedalsPerRow);
            Text(canvas, $"Badges  {medals.Current} / {medals.Total}", Fonts.Small, badgeLeft - 22, top + 46,
                Muted, HorizontalAlignment.Right);
            for (var i = 0; i < medals.Items.Count; i++)
            {
                var badge = images[ZenkovCardData.MedalKey(medals.Items[i])];
                var x = badgeLeft + 72 * (i % MedalsPerRow);
                var y = top + 10 + i / MedalsPerRow * 72;
                canvas.DrawImage(badge, badge.Bounds, new RectangleF(x, y, 72, 72), KnownResamplers.Bicubic);
            }
        }
        if (data.Goods is not { } goods)
            return;

        Text(canvas, $"Collection Showcase   {goods.Current} / {goods.Total}", Fonts.Small, 56, top + 68, Accent);
        for (var i = 0; i < goods.Items.Count; i++)
        {
            var item = goods.Items[i];
            var icon = images[ZenkovCardData.GoodsKey(item)];
            var x = 56 + i % Columns * TilePitch;
            var y = top + CollectionHeader(data) + i / Columns * TilePitch;
            Box(canvas, x, y, 76, 76, Inset, 10);
            canvas.DrawImage(icon, icon.Bounds, new RectangleF(x + 2, y + 1, 72, 72), KnownResamplers.Bicubic);
            Box(canvas, x + 40, y + 51, 36, 25, Ink, 7);
            Text(canvas, item.Number.ToString(), Fonts.Tiny, x + 58, y + 63, alignment: HorizontalAlignment.Center,
                maxWidth: 32);
        }
    }

    private static void Box(DrawingCanvas canvas, int x, int y, int width, int height, Color color, float radius = 16) =>
        canvas.Fill(Brushes.Solid(color), new RoundedRectanglePolygon(x, y, width, height, radius));

    private static void Text(DrawingCanvas canvas, string text, Font font, int x, int y, Color? color = null,
        HorizontalAlignment alignment = HorizontalAlignment.Left, int maxWidth = 0)
    {
        if (maxWidth > 0)
        {
            var width = TextMeasurer.MeasureBounds(text, new TextOptions(font)).Width;
            if (width > maxWidth)
                font = font.Family.CreateFont(font.Size * maxWidth / width);
        }
        canvas.DrawText(new RichTextOptions(font)
        {
            Origin = new PointF(x, y),
            HorizontalAlignment = alignment,
            VerticalAlignment = VerticalAlignment.Center
        }, text, Brushes.Solid(color ?? Color.White), null);
    }
}
