using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Image;
using Mehrak.Domain.Image.Models;
using Mehrak.Domain.User.Abstractions;
using Mehrak.GameApi.Zzz.Types;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Drawing.Processing;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Mehrak.Application.Zzz.CharList;

public class ZzzCharListCardService : CardServiceBase<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>
{
    private static readonly char[] RarityOrder = ['S', 'A'];

    private static readonly Color GoldBackgroundColor = Color.FromPixel(new Rgb24(183, 125, 76));
    private static readonly Color PurpleBackgroundColor = Color.FromPixel(new Rgb24(132, 104, 173));

    private static readonly Color[] RarityColors =
    [
        Color.FromPixel(new Rgb24(128, 128, 130)),
        Color.FromPixel(new Rgb24(79, 135, 111)),
        Color.FromPixel(new Rgb24(86, 130, 166)),
        PurpleBackgroundColor,
        GoldBackgroundColor,
    ];

    private readonly ZzzMetadataProvider m_Metadata;
    private readonly Dictionary<string, Image> m_ElementIcons = [];
    private readonly Dictionary<string, Image> m_SmallElementIcons = [];
    private readonly Dictionary<int, Image> m_ProfessionIcons = [];
    private readonly Dictionary<int, Image> m_StarImages = [];

    private readonly RosterImageReader m_RosterImages;

    public ZzzCharListCardService(ZzzMetadataProvider metadata,
        IImageRepository imageRepository,
        ILogger<ZzzCharListCardService> logger,
        IApplicationMetrics metrics)
        : base(
            "Zzz CharList",
            imageRepository,
            logger,
            metrics,
            LoadFonts("Assets/Fonts/zzz.ttf", 40f, 28f, null, null))
    {
        m_RosterImages = new RosterImageReader(imageRepository);
        m_Metadata = metadata;
    }

    public override async Task LoadStaticResourcesAsync(CancellationToken cancellationToken = default)
    {
        var attributeTasks = m_Metadata.AttributeAssets.Select(async name =>
        {
            await using var stream = await ImageRepository.DownloadFileToStreamAsync(
                string.Format(FileNameFormat.Zzz.AttributeName, name), cancellationToken);
            using var image = await Image.LoadAsync(stream, cancellationToken);
            return (Key: name, Large: image.Clone(x => x.Resize(40, 0, KnownResamplers.Bicubic)), Small: image.Clone(x => x.Resize(30, 0, KnownResamplers.Bicubic)));
        }).ToList();

        var professionTasks = m_Metadata.Specialties.Keys.Select(async professionId =>
        {
            var iconName = string.Format(FileNameFormat.Zzz.ProfessionName, professionId);
            await using var stream = await ImageRepository.DownloadFileToStreamAsync(iconName, cancellationToken);
            var image = await Image.LoadAsync(stream, cancellationToken);
            image.Mutate(x => x.Resize(40, 0, KnownResamplers.Bicubic));
            return (Key: professionId, Image: image);
        }).ToList();

        var starTasks = Enumerable.Range(1, 5).Select(async star =>
        {
            var iconName = string.Format(FileNameFormat.Zzz.WeaponStarName, star);
            await using var stream = await ImageRepository.DownloadFileToStreamAsync(iconName, cancellationToken);
            var image = await Image.LoadAsync(stream, cancellationToken);
            image.Mutate(x => x.Resize(65, 0, KnownResamplers.Bicubic));
            return (Key: star, Image: image);
        }).ToList();

        await Task.WhenAll(attributeTasks.Concat<Task>(professionTasks).Concat<Task>(starTasks));

        foreach (var task in attributeTasks)
        {
            var (key, large, small) = task.Result;
            m_ElementIcons[key] = large;
            m_SmallElementIcons[key] = small;
        }

        foreach (var task in professionTasks)
        {
            var (key, image) = task.Result;
            m_ProfessionIcons[key] = image;
        }

        foreach (var task in starTasks)
        {
            var (key, image) = task.Result;
            m_StarImages[key] = image;
        }
    }

    protected override Image<Rgba32> CreateBackground()
    {
        return new Image<Rgba32>(1, 1);
    }

    protected override Image<Rgba32> CreateBackground(
        ICardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)> context)
    {
        var (characters, buddies) = context.Data;
        if (!characters.TryGetNonEnumeratedCount(out var characterCount) ||
            !buddies.TryGetNonEnumeratedCount(out var buddyCount) ||
            (characterCount == 0 && buddyCount == 0))
            return CreateBackground();

        var layout = CalculateLayout(characterCount, buddyCount);
        return new Image<Rgba32>(layout.OutputWidth, layout.OutputHeight + 50);
    }

    private static ImageUtility.GridLayout CalculateLayout(int characterCount, int buddyCount) =>
        ImageUtility.CalculateSplitGridLayout(characterCount, buddyCount,
            CharacterModuleRenderer.NoWeaponCanvasSize.Width, CharacterModuleRenderer.NoWeaponCanvasSize.Height,
            [170, 50, 120, 50], 20, 80);

    public override async Task RenderCardAsync(
        Image<Rgba32> background,
        ICardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)> context,
        DisposableBag disposables,
        CancellationToken cancellationToken = default)
    {
        var charData = context.Data.Item1.ToList();
        var buddyData = context.Data.Item2.ToList();

        Logger.LogInformation("Generating character list card for user {UserId} with {CharCount} characters",
            context.UserId, charData.Count);

        var moduleStyle = new CharacterModuleStyle(
            Fonts,
            RarityColors,
            NameColor: Color.White,
            LevelTextColor: Color.White,
            LevelOverlayColor: Color.Black,
            NormalConstColor: Color.FromPixel(new Rgba32(69, 69, 69, 200)),
            GoldConstColor: Color.Gold,
            GoldConstTextColor: Color.FromPixel(new Rgb24(138, 101, 0)),
            FooterTextColor: Color.White,
            PlaceholderWeaponIcon: null,
            DrawWeapon: false,
            AvatarBorderColor: Color.Black);

        var renderer = new CharacterModuleRenderer(moduleStyle);

        var sortedCharData = charData
            .OrderByDescending(x => x.Level)
            .ThenBy(x => x.ElementType)
            .ThenByDescending(x => x.SubElementType)
            .ThenByDescending(x => x.Rarity)
            .ThenBy(x => x.Name)
            .ToList();

        var avatarTasks = m_RosterImages.LoadAvatars(
            sortedCharData.Select(x => x.ToImageName()), disposables, cancellationToken);
        var charModuleTasks = sortedCharData.Select(async (x, index) =>
        {
            var image = await avatarTasks[index];
            var asset = m_Metadata.GetAttributeAsset(x.ElementType, x.SubElementType);
            return (x, new CharacterModuleData(
                x.Name,
                x.Level,
                MapRarity(x.Rarity),
                image,
                x.Rank,
                Icon: asset is null ? null : m_SmallElementIcons.GetValueOrDefault(asset),
                Weapon: null));
        }).ToList();

        var sortedBuddyData = buddyData
            .OrderByDescending(x => x.Level)
            .ThenByDescending(x => x.Star)
            .ThenBy(x => x.Name)
            .ToList();

        var buddyImages = m_RosterImages.LoadAvatars(
            sortedBuddyData.Select(x => x.ToImageName()), disposables, cancellationToken,
            static image => image.Mutate(ctx => ctx.Crop(new Rectangle(45, 20, image.Width - 45, image.Height - 20))));
        var buddyModuleTasks = sortedBuddyData.Select(async (x, index) =>
        {
            var image = await buddyImages[index];
            return new CharacterModuleData(
                x.Name,
                x.Level,
                MapRarity(x.Rarity),
                image,
                ConstellationNum: 0,
                Icon: m_StarImages.GetValueOrDefault(x.Star),
                Weapon: null);
        }).ToList();

        var characters = Task.WhenAll(charModuleTasks);
        var buddies = Task.WhenAll(buddyModuleTasks);
        // Drain both groups before disposing images, preserving character-first error reporting.
        await Task.WhenAll(characters, buddies).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var charModules = await characters;
        var buddyModules = await buddies;

        var layout = CalculateLayout(charModules.Length, buddyModules.Length);

        var charCountByElem = charData
            .GroupBy(x => x.ElementType)
            .OrderBy(x => x.Key)
            .Select(x => new { Element = m_Metadata.GetElement(x.Key), Count = x.Count() })
            .ToList();

        var charCountByProfession = charData
            .GroupBy(x => x.AvatarProfession)
            .OrderBy(x => x.Key)
            .Select(x => new { ProfessionId = x.Key, Count = x.Count() })
            .ToList();

        var charCountByRarity = charData
            .GroupBy(x => x.Rarity.ToUpperInvariant())
            .OrderBy(x => RarityOrder.IndexOf(x.Key[0]))
            .Select(x => new { Rarity = $"{x.Key}-Rank", Count = x.Count() })
            .ToList();

        var outputWidth = layout.OutputWidth;
        var outputHeight = layout.OutputHeight + 50;
        if (background.Width != outputWidth || background.Height != outputHeight)
            background.Mutate(ctx => ctx.Resize(outputWidth, outputHeight));

        foreach (var frame in background.Frames)
        {
            frame.ProcessPixelRows(rows =>
            {
                for (var y = 0; y < rows.Height; y++)
                    rows.GetRowSpan(y).Fill(new Rgba32(27, 27, 27));
            });
        }

        background.Mutate(ctx =>
        {
            var footerModules = new List<Image<Rgba32>>();

            foreach (var entry in charCountByRarity)
            {
                var bc = entry.Rarity == "S-Rank" ? GoldBackgroundColor : PurpleBackgroundColor;
                var module = renderer.RenderFooterModule(entry.Rarity, entry.Count, bc);
                disposables.Add(module);
                footerModules.Add(module);
            }

            foreach (var entry in charCountByElem)
            {
                var element = entry.Element;
                var icon = element is null ? null : m_ElementIcons.GetValueOrDefault(element.Asset);
                var module = renderer.RenderFooterModule(element?.Name ?? "Unknown", entry.Count,
                    element?.Color ?? Color.LightGray, icon);
                disposables.Add(module);
                footerModules.Add(module);
            }

            foreach (var entry in charCountByProfession)
            {
                var name = m_Metadata.Specialties.GetValueOrDefault(entry.ProfessionId, "Unknown");
                var module = renderer.RenderFooterModule(name, entry.Count, Color.White,
                    m_ProfessionIcons.GetValueOrDefault(entry.ProfessionId));
                disposables.Add(module);
                footerModules.Add(module);
            }

            ctx.Paint(canvas =>
            {
                renderer.RenderHeader(canvas, outputWidth,
                    $"{context.GameProfile.Nickname} · IK {context.GameProfile.Level}", context.GameProfile.GameUid!);

                for (var i = 0; i < charModules.Length + buddyModules.Length; i++)
                {
                    var pos = layout.ImagePositions[i];
                    if (i < charModules.Length)
                    {
                        (var character, var moduleData) = charModules[i];
                        renderer.Render(canvas, moduleData, new Point(pos.X, pos.Y),
                            m_Metadata.GetElement(character.ElementType)?.Color);
                    }
                    else
                    {
                        renderer.Render(canvas, buddyModules[i - charModules.Length], new Point(pos.X, pos.Y), Color.LightGray);
                    }
                }

                CharacterModuleRenderer.RenderFooter(canvas, outputWidth, layout.OutputHeight, footerModules, disposables);
            });
        });

        Logger.LogInformation("Completed character list card for user {UserId} with {CharCount} characters",
            context.UserId, charData.Count);
    }

    private static int MapRarity(string rarity) => rarity.ToUpperInvariant() switch
    {
        "S" => 5,
        "A" => 4,
        "B" => 3,
        _ => 1,
    };
}
