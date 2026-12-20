using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Renderers.Extensions;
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

namespace Mehrak.Application.Zzz.Annihilation;

internal sealed class ZzzAnnihilationCardService(
    IImageRepository imageRepository,
    ILogger<ZzzAnnihilationCardService> logger,
    IApplicationMetrics metrics)
    : CardServiceBase<ZzzAnnihilationData>("Zzz Annihilation", imageRepository, logger, metrics,
        LoadFonts("Assets/Fonts/zzz.ttf", titleSize: 38, normalSize: 32, mediumSize: 26, smallSize: 21, tinySize: 16))
{
    private const int Width = 1200;
    private const int RosterLeft = 480;
    private const int BossTextLeft = 235;
    private const int StarsPerBoss = 4;
    private const int HeaderHeight = 148;
    private const int PanelHeight = 260;
    private const int PanelGap = 14;
    private const int Margin = 30;
    private static readonly Color Background = Color.ParseHex("101114");
    private static readonly Color PanelOverlay = Color.White.WithAlpha(0.1f);
    private static readonly Color Muted = Color.ParseHex("ACB0BB");
    private static readonly Color PortraitBackground = Color.ParseHex("33363C");

    public override Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    protected override Image<Rgba32> CreateBackground(ICardGenerationContext<ZzzAnnihilationData> context)
    {
        var extraSlots = context.Data.List.Max(c => Math.Max(0, c.AvatarList.Count - 3));
        return new Image<Rgba32>(Width + extraSlots * 160,
            HeaderHeight + (PanelHeight + PanelGap) * context.Data.List.Count + 55, Background.ToPixel<Rgba32>());
    }

    public override async Task RenderCardAsync(Image<Rgba32> background,
        ICardGenerationContext<ZzzAnnihilationData> context, DisposableBag disposables,
        CancellationToken cancellationToken = default)
    {
        var tasks = context.Data.GetImages().ToDictionary(asset => asset.Image.Name,
            asset => LoadImageFromRepositoryAsync(asset.Image.Name, disposables, cancellationToken));
        await Task.WhenAll(tasks.Values);
        var images = tasks.ToDictionary(pair => pair.Key, pair => pair.Value.Result);

        foreach (var name in context.Data.List.Select(c => c.Boss.ToImageName()).Distinct())
            images[name].Mutate(ctx => ctx.ApplyGradientFade(0.78f));

        var agentStats = context.GetParameter<IReadOnlyDictionary<int, AnnihilationAgentStats>>("agentStats");

        background.Mutate(ctx => ctx.Paint(canvas =>
        {
            DrawHeader(canvas, background.Width, context, images[AnnihilationImages.Star.Name]);
            for (var i = 0; i < context.Data.List.Count; i++)
            {
                var top = HeaderHeight + i * (PanelHeight + PanelGap);
                DrawChallenge(canvas, background.Width, top, context.Data.List[i], images, agentStats);
            }

            canvas.DrawAttribution(new RichTextOptions(Fonts.Tiny)
            {
                Origin = new PointF(background.Width - Margin, background.Height - 20),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextAlignment = TextAlignment.End
            });
        }));
    }

    private void DrawHeader(DrawingCanvas canvas, int width, ICardGenerationContext<ZzzAnnihilationData> context, Image star)
    {
        var data = context.Data;
        var profile = context.GameProfile;
        DrawText(canvas, "Annihilation Simulacrum", Fonts.Title, Margin, 55);
        DrawText(canvas, $"{FormatDate(data.StartTime)} - {FormatDate(data.EndTime)}", Fonts.Medium, Margin + 2, 105, Muted);

        var total = TimeSpan.FromTicks(data.List.Sum(c => c.GetDuration().Ticks));
        var timeCenter = 670 + (width - Width) / 2;
        var starsCenter = timeCenter + 145;
        DrawText(canvas, FormatDuration(total), Fonts.Title, timeCenter, 55, alignment: HorizontalAlignment.Center);
        DrawText(canvas, "Total Time", Fonts.Small, timeCenter, 105, Muted, HorizontalAlignment.Center);
        canvas.DrawImage(star, star.Bounds, new RectangleF(starsCenter - 60, 34, 42, 42), KnownResamplers.Bicubic);
        DrawText(canvas, $"x{data.List.Sum(c => c.Star)}", Fonts.Title, starsCenter - 16, 55);
        DrawText(canvas, "Stars", Fonts.Small, starsCenter, 105, Muted, HorizontalAlignment.Center);

        var player = $"{profile.Nickname} · IK {profile.Level}";
        var playerWidth = TextMeasurer.MeasureBounds(player, new TextOptions(Fonts.Normal)).Width;
        var availableWidth = width - Margin - starsCenter - 90;
        var playerFont = playerWidth > availableWidth
            ? Fonts.Normal.Family.CreateFont(Fonts.Normal.Size * availableWidth / playerWidth)
            : Fonts.Normal;
        DrawText(canvas, player, playerFont, width - Margin, 55, alignment: HorizontalAlignment.Right);
        DrawText(canvas, profile.GameUid, Fonts.Medium, width - Margin, 105, Muted, HorizontalAlignment.Right);
    }

    private void DrawChallenge(DrawingCanvas canvas, int width, int top, AnnihilationChallenge challenge,
        IReadOnlyDictionary<string, Image> images, IReadOnlyDictionary<int, AnnihilationAgentStats>? agentStats)
    {
        var boss = challenge.Boss;
        var center = top + PanelHeight / 2;
        var portrait = images[boss.ToImageName()];
        var panel = new RoundedRectanglePolygon(Margin, top, width - Margin * 2, PanelHeight, 15);
        _ = canvas.Save(ClipOptions);
        canvas.Clip(panel);
        canvas.Fill(Brushes.Solid(PanelOverlay));
        canvas.DrawImage(portrait, portrait.Bounds,
            new RectangleF(Margin, center - portrait.Height / 2f, portrait.Width, portrait.Height),
            KnownResamplers.Bicubic);
        canvas.Restore();

        DrawText(canvas, boss.Name, Fonts.Medium, BossTextLeft, center - 33, wrap: RosterLeft - BossTextLeft - 15);
        for (var i = 0; i < StarsPerBoss; i++)
        {
            var star = images[i < challenge.Star ? AnnihilationImages.Star.Name : AnnihilationImages.GrayStar.Name];
            canvas.DrawImage(star, star.Bounds, new RectangleF(BossTextLeft - 2 + i * 45, center + 22, 42, 42), KnownResamplers.Bicubic);
        }

        var slots = 3 + (width - Width) / 160;
        RosterImageBuilder.Draw(challenge.AvatarList, new RosterLayout(MaxSlots: slots),
            new Point(RosterLeft - 10, center - 90), (point, avatar) =>
            {
                var image = images[avatar.ToImageName()];
                var level = avatar.Level;
                var rank = avatar.Rank;
                if (level == 0 && agentStats != null && agentStats.TryGetValue(avatar.Id, out var stats))
                {
                    level = stats.Level;
                    if (rank == 0) rank = stats.Rank;
                }

                if (level > 0)
                    AvatarImageUtility.DrawStyledAvatarImage(canvas, point, image, avatar.Rarity[0], level, rank);
                else
                    DrawPortrait(canvas, image, new Rectangle(point, new Size(150, 180)));
            });

        var resultCenter = width - Margin - 110;
        if (boss.Medal is { } medal && !string.IsNullOrWhiteSpace(medal.Icon))
        {
            var icon = images[medal.ToImageName()];
            canvas.DrawImage(icon, icon.Bounds, new RectangleF(resultCenter - 54, center - 107, 108, 105),
                KnownResamplers.Bicubic);
        }

        if (challenge.Rank > 0)
        {
            var percent = FormattableString.Invariant($"{challenge.Rank / 100m:F2}%");
            var textWidth = TextMeasurer.MeasureBounds(percent, new TextOptions(Fonts.Normal)).Width;
            var crown = images[AnnihilationImages.Crown.Name];
            canvas.DrawImage(crown, crown.Bounds, new RectangleF(resultCenter - textWidth / 2 - 23, center - 1, 38, 38),
                KnownResamplers.Bicubic);
            DrawText(canvas, percent, Fonts.Normal, resultCenter + 22, center + 18, alignment: HorizontalAlignment.Center);
        }
        else
        {
            DrawText(canvas, "Unranked", Fonts.Medium, resultCenter, center + 18, Muted, HorizontalAlignment.Center);
        }
        DrawText(canvas, FormatDuration(challenge.GetDuration()), Fonts.Title, resultCenter, center + 69,
            alignment: HorizontalAlignment.Center);
    }

    private static void DrawPortrait(DrawingCanvas canvas, Image image, Rectangle bounds)
    {
        var path = new RoundedRectanglePolygon(bounds, 15);
        _ = canvas.Save(ClipOptions);
        canvas.Clip(path);
        canvas.Fill(Brushes.Solid(PortraitBackground), bounds);
        canvas.DrawImage(image, image.Bounds, bounds, KnownResamplers.Bicubic);
        canvas.Restore();
    }

    private static void DrawText(DrawingCanvas canvas, string text, Font font, int x, int y,
        Color? color = null, HorizontalAlignment alignment = HorizontalAlignment.Left, int wrap = -1)
    {
        canvas.DrawText(new RichTextOptions(font)
        {
            Origin = new PointF(x, y),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = alignment,
            WrappingLength = wrap
        }, text, Brushes.Solid(color ?? Color.White), null);
    }

    private static string FormatDate(ScheduleTime time) => $"{time.Day:D2}/{time.Month:D2}/{time.Year}";

    private static string FormatDuration(TimeSpan duration) => $"{(int)duration.TotalMinutes:D2}:{duration.Seconds:D2}";
}
