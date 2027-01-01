#region

using System.Numerics;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Renderers.Extensions;
using Mehrak.Domain.Image;
using Mehrak.Domain.Image.Models;
using Mehrak.Domain.User.Abstractions;
using Mehrak.GameApi.Hsr.Types;
using Mehrak.Infrastructure.Shared.Storage;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

#endregion

namespace Mehrak.Application.Hsr.Memory;

internal class HsrMemoryCardService : CardServiceBase<HsrMemoryInformation>, IDisposable
{
    private const int CardWidth = 1550;
    private const int RowCount = 6;
    private const int FixedHeight = 210 + 20 * RowCount;
    private const int QuickHeight = 180;
    private const int RegularHeight = 500;
    private const int TierceHeight = 730;
    private const int RegularClearHeight = FixedHeight + 4 * QuickHeight + 2 * RegularHeight;
    private const int TierceClearHeight = RegularClearHeight + TierceHeight - RegularHeight;

    private readonly Dictionary<int, Image<Rgba32>> m_PreparedBackgrounds = [];
    private readonly Lock m_BackgroundLock = new();
    private bool m_Disposed;

    private Image m_StarLit = null!;
    private Image m_StarUnlit = null!;
    private Image m_CycleIcon = null!;
    private Image m_ExtraStar = null!;

    public HsrMemoryCardService(IImageRepository imageRepository,
        ILogger<HsrMemoryCardService> logger,
        IApplicationMetrics metrics)
        : base(
            "Hsr MoC",
            imageRepository,
            logger,
            metrics,
            LoadFonts("Assets/Fonts/hsr.ttf", 40f, 28f, smallSize: 20f))
    {
        ArtworkReader = new QueuedImageReader(imageRepository, maxConcurrency: 12);
    }

    public override async Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default)
    {
        var downloadTasks = new[]
        {
            ImageRepository.DownloadFileToStreamAsync(FileNameFormat.Hsr.MoCStarName, cancellationToken),
            ImageRepository.DownloadFileToStreamAsync(FileNameFormat.Hsr.HourglassName, cancellationToken),
            ImageRepository.DownloadFileToStreamAsync(FileNameFormat.Hsr.MoCBackgroundName, cancellationToken),
            ImageRepository.DownloadFileToStreamAsync(FileNameFormat.Hsr.ExtraStarName, cancellationToken)
        };
        await Task.WhenAll(downloadTasks);

        var (starStream, cycleStream, bgStream, extraStarStream) =
            (downloadTasks[0].Result, downloadTasks[1].Result, downloadTasks[2].Result, downloadTasks[3].Result);

        m_StarLit = await Image.LoadAsync(starStream, cancellationToken);
        m_StarUnlit = m_StarLit.CloneAs<Rgba32>();
        m_StarUnlit.Mutate(ctx =>
        {
            ctx.Grayscale();
            ctx.Brightness(0.7f);
        });
        m_CycleIcon = await Image.LoadAsync(cycleStream, cancellationToken);
        m_ExtraStar = await Image.LoadAsync(extraStarStream, cancellationToken);

        var background = await Image.LoadAsync<Rgba32>(bgStream, cancellationToken);
        try
        {
            background.Mutate(ctx =>
            {
                ctx.Brightness(0.5f);
                ctx.GaussianBlur(5);
            });
            lock (m_BackgroundLock)
            {
                ObjectDisposedException.ThrowIf(m_Disposed, this);
                DisposeBackgrounds();
                StaticBackground = background;
            }
        }
        catch
        {
            background.Dispose();
            throw;
        }
    }

    protected override Image<Rgba32> CreateBackground(ICardGenerationContext<HsrMemoryInformation> context)
    {
        var floors = context.Data.AllFloorDetail;
        // Invalid records still go through the normal render path and its error handling.
        var height = floors == null || floors.Exists(f => f?.Name == null) ? 0 : GetLayout(floors).Height;
        lock (m_BackgroundLock)
        {
            ObjectDisposedException.ThrowIf(m_Disposed, this);
            if (height is not (RegularClearHeight or TierceClearHeight))
                return StaticBackground!.CloneAs<Rgba32>();

            // Only keep the two four-quick-row layouts, at most 25.6 MiB per singleton.
            if (!m_PreparedBackgrounds.TryGetValue(height, out var prepared))
            {
                prepared = StaticBackground!.Clone(ctx => ResizeBackground(ctx, height));
                m_PreparedBackgrounds.Add(height, prepared);
            }

            return prepared.CloneAs<Rgba32>();
        }
    }

    private static void ResizeBackground(IImageProcessingContext ctx, int height)
    {
        ctx.Resize(new ResizeOptions
        {
            CenterCoordinates = new PointF(ctx.GetCurrentSize().Width / 2f, ctx.GetCurrentSize().Height / 2f),
            Size = new Size(CardWidth, height),
            Mode = ResizeMode.Crop,
            Sampler = KnownResamplers.Bicubic
        });
    }

    private static (FloorDetail?[] Floors, int[] RowHeights, int Height) GetLayout(List<FloorDetail> records)
    {
        var floors = new FloorDetail?[RowCount * 2];
        var rowHeights = new int[RowCount];
        // Each floor uses the first matching record, even when the API returns duplicates.
        var remaining = floors.Length;
        foreach (var floor in records)
        {
            var index = HsrUtility.GetFloorNumber(floor.Name) - 1;
            if ((uint)index >= floors.Length || floors[index] != null) continue;
            floors[index] = floor;
            if (--remaining == 0) break;
        }

        for (var i = 0; i < rowHeights.Length; i++)
            rowHeights[i] = Math.Max(GetBlobHeight(floors[i * 2]), GetBlobHeight(floors[i * 2 + 1]));

        return (floors, rowHeights, FixedHeight + rowHeights.Sum());
    }

    private void DisposeBackgrounds()
    {
        foreach (var prepared in m_PreparedBackgrounds.Values)
            prepared.Dispose();
        m_PreparedBackgrounds.Clear();
        StaticBackground?.Dispose();
    }

    public void Dispose()
    {
        lock (m_BackgroundLock)
        {
            if (m_Disposed)
                return;
            m_Disposed = true;
            DisposeBackgrounds();
            m_StarLit?.Dispose();
            m_StarUnlit?.Dispose();
            m_CycleIcon?.Dispose();
            m_ExtraStar?.Dispose();
        }
    }

    public override async Task RenderCardAsync(
        Image<Rgba32> background,
        ICardGenerationContext<HsrMemoryInformation> context,
        DisposableBag disposables,
        CancellationToken cancellationToken = default)
    {
        var memoryData = context.Data;

        var avatarData = memoryData.AllFloorDetail!
            .SelectMany(x =>
                (x.Node1?.Avatars ?? []).Concat(x.Node2?.Avatars ?? []).Concat(x.Node3?.Avatars ?? []))
            .DistinctBy(x => x.Id)
            .ToList();

        var avatars = Task.WhenAll(avatarData.Select(async x =>
        {
            var image = await LoadImageFromRepositoryAsync<Rgba32>(x.ToImageName(), disposables, cancellationToken);
            return new HsrAvatar(x.Id, x.Level, x.Rarity, x.Rank, image);
        }));

        FloorDetail?[] floorDetails;
        int[] pairBlobHeights;
        Dictionary<int, HsrAvatar> avatarImages;
        try
        {
            (floorDetails, pairBlobHeights, var height) = GetLayout(memoryData.AllFloorDetail!);
            if (background.Width != CardWidth || background.Height != height)
                background.Mutate(ctx => ResizeBackground(ctx, height));
        }
        finally
        {
            // The request owns these images even if layout or resize fails.
            avatarImages = (await avatars).ToDictionary(x => x.AvatarId);
        }

        background.Mutate(ctx =>
        {
            var imageSize = ctx.GetCurrentSize();

            ctx.Paint(canvas =>
            {
                canvas.DrawText(new RichTextOptions(Fonts.Title)
                {
                    Origin = new Vector2(50, 80),
                    VerticalAlignment = VerticalAlignment.Bottom
                }, "Memory of Chaos", Brushes.Solid(Color.White), null);
                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(50, 110),
                    VerticalAlignment = VerticalAlignment.Bottom
                },
                    $"{memoryData.StartTime.Day}/{memoryData.StartTime.Month}/{memoryData.StartTime.Year} - " +
                    $"{memoryData.EndTime.Day}/{memoryData.EndTime.Month}/{memoryData.EndTime.Year}",
                    Brushes.Solid(Color.White), null);
                canvas.Draw(Pens.Solid(Color.White, 3f), new PathBuilder().AddLine(new PointF(415, 40), new PointF(415, 80)).Build());
                RichTextOptions textOptions = new(Fonts.Title)
                {
                    Origin = new Vector2(435, 80),
                    VerticalAlignment = VerticalAlignment.Bottom
                };
                var bounds = TextMeasurer.MeasureBounds(memoryData.StarNum.ToString(), textOptions);
                canvas.DrawText(textOptions, memoryData.StarNum.ToString(), Brushes.Solid(Color.White), null);
                canvas.DrawImage(m_StarLit, m_StarLit.Bounds,
                    new RectangleF((int)bounds.Right + 5, 30, m_StarLit.Width, m_StarLit.Height),
                    KnownResamplers.Bicubic);

                if (memoryData.ExtraStarNum > 0)
                {
                    textOptions.Origin = new Vector2((int)bounds.Right + 5 + m_StarLit.Width + 10, 80);
                    bounds = TextMeasurer.MeasureBounds($"{memoryData.ExtraStarNum}", textOptions);
                    canvas.DrawText(textOptions, $"{memoryData.ExtraStarNum}", Brushes.Solid(Color.White), null);
                    canvas.DrawImage(m_ExtraStar, m_ExtraStar.Bounds,
                        new RectangleF((int)bounds.Right + 5, 30, m_ExtraStar.Width, m_ExtraStar.Height),
                        KnownResamplers.Bicubic);
                }

                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(1500, 80),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom
                },
                    $"{context.GameProfile.Nickname} • TB {context.GameProfile.Level}", Brushes.Solid(Color.White), null);
                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(1500, 110),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom
                }, context.GameProfile.GameUid!, Brushes.Solid(Color.White), null);

                var yOffset = 150;
                for (var floorNumber = 0; floorNumber < floorDetails.Length; floorNumber++)
                {
                    var floorData = floorDetails[floorNumber];
                    var xOffset = floorNumber % 2 * 750 + 50;
                    var blobHeight = pairBlobHeights[floorNumber / 2];

                    canvas.DrawRoundedRectangleOverlay(700, blobHeight, new PointF(xOffset, yOffset),
                        new RoundedRectangleOverlayStyle(OverlayColor, CornerRadius: 15));

                    const int headerContentCenterOffset = 33;
                    var stageText =
                        $"{memoryData.Groups[0].Name} ({HsrUtility.GetRomanNumeral(floorNumber + 1)}){(floorData?.IsTierce == true ? " Starward Mode" : "")}";

                    var extraStarShift = (floorData?.ExtraStarNum ?? 0) * 50;
                    var roundNumberText = floorData?.RoundNum.ToString() ?? "";
                    var roundNumberWidth = (int)TextMeasurer.MeasureBounds(roundNumberText, new TextOptions(Fonts.Normal)).Width;
                    var maxTextWidth = 680 - 35 - roundNumberWidth - m_CycleIcon.Width - 150 - extraStarShift;

                    var stageTextBounds = TextMeasurer.MeasureBounds(stageText, new TextOptions(Fonts.Normal));
                    canvas.DrawText(new RichTextOptions(stageTextBounds.Width >= maxTextWidth ? Fonts.Small : Fonts.Normal)
                    {
                        Origin = new PointF(xOffset + 20, yOffset + headerContentCenterOffset),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Center,
                        WrappingLength = maxTextWidth
                    }, stageText, Brushes.Solid(Color.White), null);

                    var starX = xOffset + 630;

                    if (floorData?.ExtraStarNum > 0)
                    {
                        for (var i = 0; i < floorData.ExtraStarNum; i++)
                        {
                            canvas.DrawImage(m_ExtraStar, m_ExtraStar.Bounds,
                                new RectangleF(starX, yOffset + 5, m_ExtraStar.Width, m_ExtraStar.Height),
                                KnownResamplers.Bicubic);
                            starX -= 50;
                        }
                    }

                    for (var i = 2; i >= 0; i--)
                    {
                        var starImage = i < (floorData?.StarNum ?? 0) ? m_StarLit : m_StarUnlit;
                        canvas.DrawImage(starImage, starImage.Bounds,
                            new RectangleF(starX, yOffset + 5, starImage.Width, starImage.Height),
                            KnownResamplers.Bicubic);
                        starX -= 50;
                    }

                    if (floorData == null || floorData.IsFast)
                    {
                        canvas.DrawText(new RichTextOptions(Fonts.Normal)
                        {
                            Origin = new PointF(xOffset + 350, yOffset + blobHeight / 2 + 10),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }, floorData?.IsFast ?? false ? "Quick Clear" : "No Clear Records",
                            Brushes.Solid(Color.White), null);
                    }
                    else
                    {
                        const int contentStart = 65;
                        const int regionHeight = 200;
                        var sectionHeight = (blobHeight - contentStart) / (floorData.IsTierce ? 3 : 2);

                        var sep1Y = contentStart + sectionHeight;
                        var sep2Y = contentStart + sectionHeight * 2;

                        var nodeSectionOffset = (sectionHeight - regionHeight) / 2;
                        DrawNodeInformation(canvas, new Point(xOffset + 25, yOffset + contentStart + nodeSectionOffset),
                            floorData.Node1, avatarImages);

                        canvas.Draw(Pens.Solid(Color.White, 2f), new PathBuilder().AddLine(
                            new PointF(xOffset + 20, yOffset + sep1Y),
                            new PointF(xOffset + 680, yOffset + sep1Y)).Build());

                        DrawNodeInformation(canvas, new Point(xOffset + 25, yOffset + sep1Y + nodeSectionOffset),
                            floorData.Node2, avatarImages);

                        if (floorData.IsTierce)
                        {
                            canvas.Draw(Pens.Solid(Color.White, 2f), new PathBuilder().AddLine(
                                new PointF(xOffset + 20, yOffset + sep2Y),
                                new PointF(xOffset + 680, yOffset + sep2Y)).Build());
                            DrawNodeInformation(canvas, new Point(xOffset + 25, yOffset + sep2Y + nodeSectionOffset),
                                floorData.Node3, avatarImages);
                        }

                        canvas.Draw(Pens.Solid(Color.White, 2f), new PathBuilder().AddLine(
                            new PointF(xOffset + 520 - extraStarShift, yOffset + 10),
                            new PointF(xOffset + 520 - extraStarShift, yOffset + 55)).Build());
                        canvas.DrawText(new RichTextOptions(Fonts.Normal)
                        {
                            Origin = new PointF(xOffset + 470 - extraStarShift, yOffset + headerContentCenterOffset),
                            HorizontalAlignment = HorizontalAlignment.Right,
                            VerticalAlignment = VerticalAlignment.Center
                        }, floorData.RoundNum.ToString(), Brushes.Solid(Color.White), null);
                        canvas.DrawImage(m_CycleIcon, m_CycleIcon.Bounds,
                            new RectangleF(xOffset + 470 - extraStarShift, yOffset + headerContentCenterOffset - m_CycleIcon.Height / 2, m_CycleIcon.Width, m_CycleIcon.Height),
                            KnownResamplers.Bicubic);
                    }

                    if (floorNumber % 2 == 1) yOffset += blobHeight + 20;
                }

                canvas.DrawAttribution(new RichTextOptions(Fonts.Tiny)
                {
                    Origin = new PointF(imageSize.Width - 20, imageSize.Height - 20),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    TextAlignment = TextAlignment.End,
                }
                );
            });
        });
    }

    private void DrawNodeInformation(
        DrawingCanvas canvas,
        Point point,
        NodeInformation? nodeData,
        Dictionary<int, HsrAvatar> avatarImages)
    {
        using var region = canvas.CreateRegion(new Rectangle(point, new Size(650, 200)));

        if (nodeData == null)
        {
            region.DrawText(new RichTextOptions(Fonts.Normal)
            {
                Origin = new PointF(325, 100),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }, "No Clear Record", Brushes.Solid(Color.White), null);
            return;
        }

        RosterImageBuilder.Draw(
            nodeData.Avatars.Select(x => avatarImages[x.Id]),
            new RosterLayout(MaxSlots: 4),
            new Point(10, 5),
            (point, avatar) => avatar.DrawStyledAvatarImage(region, point));
    }

    private static int GetBlobHeight(FloorDetail? floor)
    {
        if (floor == null || floor.IsFast) return QuickHeight;
        if (floor.IsTierce) return TierceHeight;
        return RegularHeight;
    }
}
