using Mehrak.Domain.Image.Models;
using Mehrak.GameApi.Zzz.Types;

namespace Mehrak.Application.Zzz.Zenkov;

internal sealed record ZenkovCardData(
    ZenkovSeason? Season, ZenkovDuty? Duty, long WeeklyHours,
    string? TotalExtracted, string? Valuables, string? MillionEvacuations,
    List<ZenkovMap> Maps, ZenkovShowcase<ZenkovMedal>? Medals, ZenkovShowcase<ZenkovGoods>? Goods)
{
    public static ZenkovCardData From(ZzzZenkovData data)
    {
        // Fingerprint only the countdown precision and unlocked items shown on the card.
        var season = data.Season;
        var medals = data.Collection?.Medals;
        var goods = data.Collection?.Goods;
        return new ZenkovCardData(
            season is null ? null : season with
            {
                RefreshTime = season.RefreshTime - season.RefreshTime % TimeSpan.SecondsPerDay
            },
            data.Duty, data.Duty is null ? 0 : data.RefreshTime / TimeSpan.SecondsPerHour,
            data.TotalExtracted, data.Valuables, data.MillionEvacuations, data.Maps,
            medals is null ? null : medals with { Items = medals.Items.Where(m => m.Unlocked).ToList() },
            goods is null ? null : goods with
            {
                Items = goods.Items.Where(g => g.Unlocked)
                    .OrderByDescending(g => g.Number).ThenBy(g => g.Id).ToList()
            });
    }

    public IEnumerable<ImageData> Images()
    {
        foreach (var medal in Medals?.Items ?? [])
            yield return new ImageData(MedalKey(medal), medal.Icon);
        foreach (var item in Goods?.Items ?? [])
            yield return new ImageData(GoodsKey(item), item.Icon);
    }

    public static string MedalKey(ZenkovMedal medal) => string.Format(FileNameFormat.Zzz.ZenkovMedalName, medal.Id);
    public static string GoodsKey(ZenkovGoods item) => string.Format(FileNameFormat.Zzz.ZenkovGoodsName, item.Id);
}
