#region

using System.Numerics;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Renderers.Extensions;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Image;
using Mehrak.Domain.Image.Models;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Utility;
using Mehrak.Domain.User.Abstractions;
using Mehrak.GameApi.Genshin.Types;
using Mehrak.Infrastructure.Shared.Storage;
using SixLabors.Fonts;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

#endregion

namespace Mehrak.Application.Genshin.Stygian;

public class GenshinStygianCardService : CardServiceBase<StygianData>
{
    // One lineup of three bosses, at most 10.2 MiB of encoded bytes and transformed pixels.
    private const int MonsterCapacity = 3;
    private const int MaxMonsterBytes = 2 * 1024 * 1024;
    private const int MaxMonsterPixels = 600 * 600;
    private readonly Queue<PreparedMonster> m_Monsters = new(MonsterCapacity);
    private readonly Lock m_MonsterLock = new();
    private Image<Rgba32>[] m_DifficultyLogo = [];

    private sealed record PreparedMonster(byte[] Source, Size Size, Rgba32[] Pixels);

    public GenshinStygianCardService(IImageRepository imageRepository, ILogger<GenshinStygianCardService> logger, IApplicationMetrics metrics)
        : base(
            "Genshin Stygian",
            imageRepository,
            logger,
            metrics,
            LoadFonts("Assets/Fonts/genshin.ttf", titleSize: 40, normalSize: 28, smallSize: null))
    {
        ArtworkReader = new QueuedImageReader(imageRepository, maxConcurrency: 24);
    }

    public override async Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default)
    {
        // ponytail: parallel image loads, was sequential ToAsyncEnumerable
        var medalTasks = Enumerable.Range(0, 7).Select(async x =>
        {
            await using var stream = await ImageRepository.DownloadFileToStreamAsync(string.Format(FileNameFormat.Genshin.StygianMedalName, x), cancellationToken);
            return await Image.LoadAsync<Rgba32>(stream, cancellationToken);
        }).ToList();
        await Task.WhenAll(medalTasks);
        m_DifficultyLogo = medalTasks.Select(t => t.Result).ToArray();

        StaticBackground = await Image.LoadAsync<Rgba32>(
            await ImageRepository.DownloadFileToStreamAsync(FileNameFormat.Genshin.StygianBackgroundName, cancellationToken),
            cancellationToken);
    }

    public override async Task RenderCardAsync(
        Image<Rgba32> background,
        ICardGenerationContext<StygianData> context,
        DisposableBag disposables,
        CancellationToken cancellationToken = default)
    {
        var stygianInfo = context.Data;

        var stygianData = stygianInfo.Single;
        var avatarItems = stygianData.Challenge!
            .SelectMany(x => x.Teams).DistinctBy(x => x.AvatarId).ToList();
        var bestAvatarItems = stygianData.Challenge!.SelectMany(x => x.BestAvatar)
            .DistinctBy(x => x.AvatarId).ToList();
        var monsterItems = stygianData.Challenge!.Select(x => x.Monster).ToList();

        var avatars = Task.WhenAll(avatarItems.Select(async x =>
        {
            var image = await LoadImageFromRepositoryAsync(x.ToImageName(), disposables, cancellationToken);
            return new GenshinAvatar(x.AvatarId, x.Level, x.Rarity, x.Rank, image);
        }));
        var bestAvatars = Task.WhenAll(bestAvatarItems.Select(async x =>
        {
            var image = await LoadImageFromRepositoryAsync(x.ToImageName(), disposables, cancellationToken);
            image.Mutate(i => i.Resize(100, 0, KnownResamplers.Bicubic));
            return (x.AvatarId, Image: image);
        }));
        var monsters = Task.WhenAll(monsterItems.Select(async x =>
        {
            var image = await LoadMonsterAsync(x.ToImageName(), disposables, cancellationToken);
            return (x.MonsterId, Image: image);
        }));

        // Finish every load before disposing any images, then report failures in the original order.
        await Task.WhenAll(avatars, bestAvatars, monsters).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var avatarImages = (await avatars).ToDictionary(x => x.AvatarId);
        var bestAvatarImages = (await bestAvatars).ToDictionary(x => x.AvatarId, x => x.Image);
        var monsterImages = (await monsters).ToDictionary(x => x.MonsterId, x => x.Image);

        var tzi = context.GetParameter<Server>("server").GetTimeZoneInfo();

        background.Mutate(ctx =>
        {
            ctx.Paint(canvas =>
            {
                canvas.DrawText(new RichTextOptions(Fonts.Title)
                {
                    Origin = new Vector2(50, 80),
                    VerticalAlignment = VerticalAlignment.Bottom
                }, "Stygian Onslaught", Brushes.Solid(Color.White), null);
                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(50, 130),
                    VerticalAlignment = VerticalAlignment.Bottom
                },
                    $"{DateTimeOffset.FromUnixTimeSeconds(long.Parse(stygianInfo.Schedule!.StartTime))
                        .ToOffset(tzi.BaseUtcOffset):dd/MM/yyyy} - " +
                    $"{DateTimeOffset.FromUnixTimeSeconds(long.Parse(stygianInfo.Schedule!.EndTime))
                        .ToOffset(tzi.BaseUtcOffset):dd/MM/yyyy}",
                    Brushes.Solid(Color.White), null);

                canvas.DrawText(new RichTextOptions(Fonts.Title)
                {
                    Origin = new Vector2(940, 130),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Right
                }, $"{stygianData.StygianBestRecord!.Second}s", Brushes.Solid(Color.White), null);

                var medalImage =
                    m_DifficultyLogo[
                        GetMedalIndex(stygianData.StygianBestRecord.Difficulty, stygianData.StygianBestRecord.Second)];
                canvas.DrawImage(medalImage, medalImage.Bounds,
                    new RectangleF(960, 60, medalImage.Width, medalImage.Height), KnownResamplers.Bicubic);

                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(1650, 80),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Right
                }, $"{context.GameProfile.Nickname}·AR {context.GameProfile.Level}", Brushes.Solid(Color.White), null);
                canvas.DrawText(new RichTextOptions(Fonts.Normal)
                {
                    Origin = new Vector2(1650, 130),
                    VerticalAlignment = VerticalAlignment.Bottom,
                    HorizontalAlignment = HorizontalAlignment.Right
                },
                    $"{context.GameProfile.GameUid}", Brushes.Solid(Color.White), null);

                for (var i = 0; i < stygianData.Challenge!.Count; i++)
                {
                    var challenge = stygianData.Challenge[i];
                    var yOffset = 170 + i * 320;
                    DrawChallengeImage(canvas, new Point(50, yOffset), challenge,
                        challenge.Teams.Select(x => avatarImages[x.AvatarId]), monsterImages[challenge.Monster.MonsterId]);

                    for (var j = 0; j < challenge.BestAvatar.Count; j++)
                    {
                        canvas.DrawRoundedRectangleOverlay(580, 145, new PointF(1070, yOffset + j * 155),
                            new RoundedRectangleOverlayStyle(OverlayColor, CornerRadius: 15));
                        var bestAvatar = challenge.BestAvatar[j];
                        var avatarImage = bestAvatarImages[bestAvatar.AvatarId];
                        canvas.DrawImage(avatarImage, avatarImage.Bounds,
                            new RectangleF(1070, yOffset + 5 + j * 155, avatarImage.Width, avatarImage.Height), KnownResamplers.Bicubic);
                        canvas.DrawText(new RichTextOptions(Fonts.Normal)
                        {
                            Origin = new Vector2(1180, yOffset + 70 + j * 155),
                            VerticalAlignment = VerticalAlignment.Center,
                            WrappingLength = 275
                        }, GetBestAvatarString(bestAvatar.Type), Brushes.Solid(Color.White), null);
                        canvas.DrawText(new RichTextOptions(Fonts.Normal)
                        {
                            Origin = new Vector2(1600, yOffset + 70 + j * 155),
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = HorizontalAlignment.Right
                        }, bestAvatar.Dps, Brushes.Solid(Color.White), null);
                    }
                }

                canvas.DrawAttribution(new RichTextOptions(Fonts.Tiny)
                {
                    Origin = new PointF(background.Width - 20, background.Height - 20),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    TextAlignment = TextAlignment.End,
                }
                );
            });
        });
    }

    // A repository key may point to replacement artwork. Only exact matches can skip decoding.
    private PreparedMonster? FindMonster(ReadOnlySpan<byte> source)
    {
        foreach (var monster in m_Monsters)
            if (source.SequenceEqual(monster.Source))
                return monster;

        return null;
    }

    private async Task<Image> LoadMonsterAsync(string name, DisposableBag disposables, CancellationToken cancellationToken)
    {
        byte[]? source = null;
        Image image;
        await using (var stream = await OpenArtworkAsync(name, cancellationToken))
        {
            if (stream is MemoryStream memory && memory.GetType() == typeof(MemoryStream) &&
                memory.CanSeek && memory.Position == 0 && memory.Length is > 0 and <= MaxMonsterBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Queued readers receive a private stream without access to the shared buffer.
                if (!memory.TryGetBuffer(out var buffer))
                {
                    source = memory.ToArray();
                    buffer = source;
                }

                PreparedMonster? cached;
                lock (m_MonsterLock)
                    cached = FindMonster(buffer);
                if (cached != null)
                {
                    var copy = Image.LoadPixelData<Rgba32>(cached.Pixels, cached.Size.Width, cached.Size.Height);
                    disposables.Add(copy);
                    return copy;
                }

                source ??= buffer.ToArray();
            }

            image = await LoadImageFromStreamAsync(stream, disposables, cancellationToken);
        }

        image.Mutate(ctx =>
        {
            ctx.Resize(0, 600, KnownResamplers.Bicubic);
            ctx.ApplyGradientFade(0.65f, EasingType.InQuint);
            ctx.Transform(new AffineTransformBuilder().AppendTranslation(new PointF(-100, -125)));
        });

        if (source != null && image is Image<Rgba32> rgba && rgba.Frames.Count == 1 &&
            (long)rgba.Width * rgba.Height <= MaxMonsterPixels)
        {
            lock (m_MonsterLock)
            {
                if (FindMonster(source) == null)
                {
                    var pixels = GC.AllocateUninitializedArray<Rgba32>(rgba.Width * rgba.Height);
                    rgba.CopyPixelDataTo(pixels);
                    if (m_Monsters.Count == MonsterCapacity)
                        m_Monsters.Dequeue();
                    m_Monsters.Enqueue(new PreparedMonster(source, rgba.Size, pixels));
                }
            }
        }

        return image;
    }

    private void DrawChallengeImage(DrawingCanvas canvas, Point location, Challenge data, IEnumerable<GenshinAvatar> teamAvatars, Image monsterImage)
    {
        using var region = canvas.CreateRegion(new Rectangle(location, new Size(1000, 300)));
        _ = region.Save(ClipOptions);
        region.Clip(new RoundedRectanglePolygon(new RectangleF(Point.Empty, new Size(1000, 300)), 15));

        region.Fill(Brushes.Solid(OverlayColor));
        region.DrawImage(monsterImage, monsterImage.Bounds,
            new RectangleF(0, 0, monsterImage.Width, monsterImage.Height), KnownResamplers.Bicubic);

        region.Restore();

        RosterImageBuilder.Draw(
            teamAvatars,
            new RosterLayout(MaxSlots: 4),
            new Point(340, 100),
            (point, avatar) => avatar.DrawStyledAvatarImage(region, point));

        region.DrawText(new RichTextOptions(Fonts.Normal)
        {
            Origin = new Vector2(970, 65),
            VerticalAlignment = VerticalAlignment.Bottom,
            HorizontalAlignment = HorizontalAlignment.Right
        }, $"{data.Second}s", Brushes.Solid(Color.White), null);
    }

    private static int GetMedalIndex(int difficulty, int clearTime)
    {
        return difficulty switch
        {
            6 => clearTime <= 180 ? 6 : 5,
            _ => difficulty - 1
        };
    }

    private static string GetBestAvatarString(int type)
    {
        return type switch
        {
            1 => "Strongest Single Strike",
            2 => "Highest Total Damage Dealt",
            _ => throw new ArgumentOutOfRangeException(nameof(type), type, null)
        };
    }
}
