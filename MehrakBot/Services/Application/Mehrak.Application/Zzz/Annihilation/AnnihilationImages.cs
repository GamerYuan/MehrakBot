using Mehrak.Application.Shared.Builders;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Image.Abstractions;
using Mehrak.Domain.Image.Models;
using Mehrak.GameApi.Zzz.Types;

namespace Mehrak.Application.Zzz.Annihilation;

internal static class AnnihilationImages
{
    private const string IconBase = "https://act.hoyolab.com/app/zzz-game-record/images/";
    internal static readonly ImageData Star = new("zzz/annihilation_star.png", IconBase + "star-light.d591d065.png");
    internal static readonly ImageData GrayStar = new("zzz/annihilation_star_gray.png", IconBase + "star-gray.53e3ee51.png");
    internal static readonly ImageData Crown = new("zzz/annihilation_crown.png", IconBase + "crown.43712946.png");

    private static readonly IImageProcessor BossProcessor = new ImageProcessorBuilder().Resize(0, 300).Build();

    internal static IEnumerable<(IImageData Image, IImageProcessor Processor)> GetImages(this ZzzAnnihilationData data)
    {
        yield return (Star, ImageProcessors.None);
        yield return (GrayStar, ImageProcessors.None);
        yield return (Crown, ImageProcessors.None);
        foreach (var asset in data.List.SelectMany(GetChallengeImages).DistinctBy(asset => asset.Image.Name))
            yield return asset;
    }

    private static IEnumerable<(IImageData Image, IImageProcessor Processor)> GetChallengeImages(AnnihilationChallenge challenge)
    {
        var boss = challenge.Boss;
        yield return (new ImageData(boss.ToImageName(), boss.Icon), BossProcessor);
        if (boss.Medal is { } medal && !string.IsNullOrWhiteSpace(medal.Icon))
            yield return (new ImageData(medal.ToImageName(), medal.Icon), ImageProcessors.None);

        foreach (var avatar in challenge.AvatarList)
            yield return (avatar.ToImageData(), ImageProcessors.AvatarProcessor);
    }
}
