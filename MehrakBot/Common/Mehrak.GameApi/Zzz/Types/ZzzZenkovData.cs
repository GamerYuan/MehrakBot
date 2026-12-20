using System.Text.Json.Serialization;

namespace Mehrak.GameApi.Zzz.Types;

public sealed class ZzzZenkovData
{
    [JsonPropertyName("abyss_unlock")] public required bool AbyssUnlock { get; init; }
    [JsonPropertyName("abyss_duty")] public ZenkovDuty? Duty { get; init; }
    [JsonPropertyName("refresh_time")] public int RefreshTime { get; init; }
    [JsonPropertyName("collect_total_value")] public string? TotalExtracted { get; init; }
    [JsonPropertyName("big_red_num")] public string? Valuables { get; init; }
    [JsonPropertyName("millions_evacuations")] public string? MillionEvacuations { get; init; }
    [JsonPropertyName("season_data")] public ZenkovSeason? Season { get; init; }
    [JsonPropertyName("map_list")] public required List<ZenkovMap> Maps { get; init; }
    [JsonPropertyName("collection_data")] public ZenkovCollection? Collection { get; init; }
}

public sealed record ZenkovDuty(
    [property: JsonPropertyName("cur_duty")] int Current,
    [property: JsonPropertyName("max_duty")] int Max);

public sealed record ZenkovSeason(
    [property: JsonPropertyName("cur_season_id")] int Id,
    [property: JsonPropertyName("season_level")] int Level,
    [property: JsonPropertyName("season_stage")] int Phase,
    [property: JsonPropertyName("season_quest")] ZenkovQuest? Quest,
    [property: JsonPropertyName("season_coin")] ZenkovCoin? Coin,
    [property: JsonPropertyName("refresh_time")] long RefreshTime);

public sealed record ZenkovQuest(
    [property: JsonPropertyName("cur_quest")] int Current,
    [property: JsonPropertyName("max_quest")] int Max);

public sealed record ZenkovCoin(
    [property: JsonPropertyName("cur_coin")] int Current,
    [property: JsonPropertyName("max_coin")] int Max);

public sealed record ZenkovMap(
    [property: JsonPropertyName("map_name")] string Name,
    [property: JsonPropertyName("hell_unlock")] bool HighRiskUnlocked,
    [property: JsonPropertyName("is_challenge")] bool Challenged,
    [property: JsonPropertyName("leave_percent")] int EvacuationRate,
    [property: JsonPropertyName("max_price")] string? MaxExtracted,
    [property: JsonPropertyName("max_rank")] int Rank,
    [property: JsonPropertyName("is_show_percent")] bool IsPercent);

public sealed record ZenkovCollection(
    [property: JsonPropertyName("medal_data")] ZenkovShowcase<ZenkovMedal>? Medals,
    [property: JsonPropertyName("goods_data")] ZenkovShowcase<ZenkovGoods>? Goods);

public sealed record ZenkovShowcase<T>(
    [property: JsonPropertyName("list")] List<T> Items,
    [property: JsonPropertyName("cur")] int Current,
    [property: JsonPropertyName("total")] int Total);

public sealed record ZenkovMedal(
    [property: JsonPropertyName("medal_id")] int Id,
    [property: JsonPropertyName("medal_icon")] string Icon,
    [property: JsonPropertyName("unlock")] bool Unlocked);

public sealed record ZenkovGoods(
    [property: JsonPropertyName("goods_id")] int Id,
    [property: JsonPropertyName("goods_icon")] string Icon,
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("unlock")] bool Unlocked);
