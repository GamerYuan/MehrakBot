using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.GameApi.Shared;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging;

namespace Mehrak.GameApi.Zzz;

public sealed class ZzzAnnihilationApiService(
    IHttpClientFactory clientFactory,
    ILogger<ZzzAnnihilationApiService> logger)
    : IApiService<GameApiResponse<ZzzAnnihilationData>, BaseHoYoApiContext>
{
    private const string Endpoint = HoYoLabDomains.ActPublicApi + "/event/game_record_zzz/api/zzz/holo_boss_detail";
    private const string ErrorMessage = "An unknown error occurred when accessing HoYoLAB API. Please try again later";

    public async Task<Result<GameApiResponse<ZzzAnnihilationData>>> GetAsync(BaseHoYoApiContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(context.GameUid) || string.IsNullOrEmpty(context.Region))
            return Result<GameApiResponse<ZzzAnnihilationData>>.Failure(StatusCode.BadParameter,
                "Game UID or region is null or empty");

        var requestUri = $"{Endpoint}?region={context.Region}&uid={context.GameUid}&schedule_type=1";
        try
        {
            using var scope = new HoYoLabRequestScope(cancellationToken);
            var response = await HoYoLabApi.ExecuteAsync(
                new HoYoLabRequest { RequestUri = requestUri, CookieFormat = "ltoken_v2={1}; ltuid_v2={0};" },
                new HoYoLabEnvelopePolicy<ZzzAnnihilationData>
                {
                    AdditionalAuthRetcode = HoYoLabRetcodes.AccountAuth,
                    UnknownRetcode = ErrorMessage
                },
                new HoYoLabCredentials(context.UserId, context.LtUid, context.LToken),
                clientFactory, logger, scope.Token);
            if (!response.IsSuccess)
                return response.Error;

            var data = response.Data;
            if (!data.Unlock)
                return Result<GameApiResponse<ZzzAnnihilationData>>.Success(
                    GameApiResponse<ZzzAnnihilationData>.Locked(), requestUri: requestUri);

            if (data.List is { Count: 0 })
                return Result<GameApiResponse<ZzzAnnihilationData>>.Success(
                    GameApiResponse<ZzzAnnihilationData>.Empty(), requestUri: requestUri);

            if (!IsValidDate(data.StartTime) || !IsValidDate(data.EndTime) ||
                data.List is null || !data.List.All(IsValidChallenge))
                return HoYoLabApi.InvalidEndpointData<ZzzAnnihilationData>(
                    requestUri, logger, context.UserId, ErrorMessage);

            return Result<GameApiResponse<ZzzAnnihilationData>>.Success(
                GameApiResponse<ZzzAnnihilationData>.Available(data), requestUri: requestUri);
        }
        catch (OperationCanceledException)
        {
            return Result<GameApiResponse<ZzzAnnihilationData>>.FromCancellation(cancellationToken, requestUri);
        }
        catch (Exception ex)
        {
            GameApiLog.LogException(logger, Endpoint, context.UserId, ex);
            return Result<GameApiResponse<ZzzAnnihilationData>>.Failure(StatusCode.BotError,
                "An error occurred while retrieving Annihilation Simulacrum data", requestUri);
        }
    }

    private static bool IsValidDate(ScheduleTime? time) =>
        time is not null && GameApiPayloadValidation.IsValidCalendarTime(
            time.Year, time.Month, time.Day, time.Hour, time.Minute, time.Second);

    private static bool IsValidChallenge(AnnihilationChallenge? challenge) =>
        challenge is { Star: >= 0, Boss: not null, AvatarList: not null } &&
        challenge.ChallengeTime is { Hour: >= 0 and <= 23, Minute: >= 0 and <= 59, Second: >= 0 and <= 59 } &&
        !string.IsNullOrWhiteSpace(challenge.Boss.Name) && !string.IsNullOrWhiteSpace(challenge.Boss.Icon) &&
        challenge.AvatarList.All(avatar => avatar is not null && !string.IsNullOrWhiteSpace(avatar.Rarity) &&
            !string.IsNullOrWhiteSpace(avatar.RoleSquareUrl));
}
