using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.GameApi.Shared;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging;

namespace Mehrak.GameApi.Zzz;

public sealed class ZzzZenkovApiService(
    IHttpClientFactory clientFactory,
    ILogger<ZzzZenkovApiService> logger)
    : IApiService<GameApiResponse<ZzzZenkovData>, BaseHoYoApiContext>
{
    private const string Endpoint = HoYoLabDomains.ActPublicApi + "/event/game_record_zzz/api/zzz/zenkov_abstract_info";
    private const string ErrorMessage = "An unknown error occurred when accessing HoYoLAB API. Please try again later";

    public async Task<Result<GameApiResponse<ZzzZenkovData>>> GetAsync(BaseHoYoApiContext context,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(context.GameUid) || string.IsNullOrEmpty(context.Region))
            return Result<GameApiResponse<ZzzZenkovData>>.Failure(StatusCode.BadParameter,
                "Game UID or region is null or empty");

        var requestUri = $"{Endpoint}?region={context.Region}&uid={context.GameUid}";
        try
        {
            using var scope = new HoYoLabRequestScope(cancellationToken);
            var response = await HoYoLabApi.ExecuteAsync(
                new HoYoLabRequest { RequestUri = requestUri, CookieFormat = "ltoken_v2={1}; ltuid_v2={0};" },
                new HoYoLabEnvelopePolicy<ZzzZenkovData>
                {
                    AdditionalAuthRetcode = HoYoLabRetcodes.AccountAuth,
                    UnknownRetcode = ErrorMessage
                },
                new HoYoLabCredentials(context.UserId, context.LtUid, context.LToken),
                clientFactory, logger, scope.Token);
            if (!response.IsSuccess)
                return response.Error;

            var data = response.Data;
            if (!data.AbyssUnlock)
                return Result<GameApiResponse<ZzzZenkovData>>.Success(
                    GameApiResponse<ZzzZenkovData>.Locked(), requestUri: requestUri);

            if (data.Maps is null || data.Maps.Any(map => map is null || string.IsNullOrWhiteSpace(map.Name)
                    || map.EvacuationRate is < 0 or > 10000) ||
                data.Collection?.Goods is { } goods && (goods.Items is null ||
                    goods.Items.Any(item => item is null || item.Unlocked &&
                        (item.Number < 0 || string.IsNullOrWhiteSpace(item.Icon)))) ||
                data.Collection?.Medals is { } medals && (medals.Items is null ||
                    medals.Items.Any(item => item is null || item.Unlocked && string.IsNullOrWhiteSpace(item.Icon))))
                return HoYoLabApi.InvalidEndpointData<ZzzZenkovData>(requestUri, logger, context.UserId, ErrorMessage);

            var empty = data.Season is null && data.Duty is null && data.Maps.Count == 0 &&
                data.Collection is null && string.IsNullOrWhiteSpace(data.TotalExtracted) &&
                string.IsNullOrWhiteSpace(data.Valuables) && string.IsNullOrWhiteSpace(data.MillionEvacuations);
            return Result<GameApiResponse<ZzzZenkovData>>.Success(
                empty ? GameApiResponse<ZzzZenkovData>.Empty() : GameApiResponse<ZzzZenkovData>.Available(data),
                requestUri: requestUri);
        }
        catch (OperationCanceledException)
        {
            return Result<GameApiResponse<ZzzZenkovData>>.FromCancellation(cancellationToken, requestUri);
        }
        catch (Exception ex)
        {
            GameApiLog.LogException(logger, Endpoint, context.UserId, ex);
            return Result<GameApiResponse<ZzzZenkovData>>.Failure(StatusCode.BotError,
                "An error occurred while retrieving Enigma of the Labyrinth data", requestUri);
        }
    }
}
