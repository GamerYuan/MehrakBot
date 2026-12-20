using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Mehrak.Domain.Image.Models;

namespace Mehrak.GameApi.Zzz.Types;

public sealed class ZzzAnnihilationData
{
    [JsonPropertyName("start_time")] public required ScheduleTime StartTime { get; init; }
    [JsonPropertyName("end_time")] public required ScheduleTime EndTime { get; init; }
    [JsonPropertyName("list")] public required List<AnnihilationChallenge> List { get; init; }
    [JsonPropertyName("unlock")] public required bool Unlock { get; init; }
}

public sealed class AnnihilationChallenge
{
    [JsonPropertyName("rank")] public int Rank { get; init; }
    [JsonPropertyName("star")] public required int Star { get; init; }
    [JsonPropertyName("challenge_time")] public required ScheduleTime ChallengeTime { get; init; }
    [JsonPropertyName("boss")] public required AnnihilationBoss Boss { get; init; }
    [JsonPropertyName("avatar_list")] public required List<ZzzChallengeAvatar> AvatarList { get; init; }

    public TimeSpan GetDuration() => new(ChallengeTime.Hour, ChallengeTime.Minute, ChallengeTime.Second);
}

public sealed class AnnihilationBoss
{
    [JsonPropertyName("icon")] public required string Icon { get; init; }
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("medal")] public AnnihilationMedal? Medal { get; init; }

    public string ToImageName() => string.Format(FileNameFormat.Zzz.AnnihilationBossName,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Icon))));
}

public sealed class AnnihilationMedal
{
    [JsonPropertyName("medal_icon")] public string? Icon { get; init; }
    [JsonPropertyName("medal_id")] public int Id { get; init; }
    [JsonPropertyName("is_no_injured")] public bool IsNoInjured { get; init; }

    public string ToImageName() => string.Format(FileNameFormat.Zzz.AnnihilationMedalName, Id);
}
