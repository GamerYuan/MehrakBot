#region

using System.Text.Json;
using Mehrak.Application.Genshin;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Builders;
using Mehrak.Application.Shared.Services;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Card;
using Mehrak.Domain.Character;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.GameRole;
using Mehrak.GameApi.Genshin.Types;
using Mehrak.GameApi.Shared.Types;
using Mehrak.Infrastructure.User;

#endregion

namespace Mehrak.Application.Services.Genshin.Theater;

public class GenshinTheaterApplicationService : BaseAttachmentApplicationService
{
    private readonly ICardService<GenshinTheaterInformation>
        m_CardService;

    private readonly IApiService<GameApiResponse<GenshinTheaterResponseData>, BaseHoYoApiContext> m_ApiService;

    private readonly ICharacterApiService<GenshinBasicCharacterData, GenshinCharacterDetail, GenshinCharacterApiContext>
        m_CharacterApiService;

    private readonly IImageUpdaterService m_ImageUpdaterService;


    protected override string CommandName => "Theater";
    protected override string CardName => "Imaginarium Theater";
    public GenshinTheaterApplicationService(
        ICardService<GenshinTheaterInformation> cardService,
        IApiService<GameApiResponse<GenshinTheaterResponseData>, BaseHoYoApiContext> apiService,
        ICharacterApiService<GenshinBasicCharacterData, GenshinCharacterDetail, GenshinCharacterApiContext>
            characterApiService,
        IImageUpdaterService imageUpdaterService,
        IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
        UserDbContext userContext,
        IAttachmentStorageService attachmentStorageService,
        ILogger<GenshinTheaterApplicationService> logger)
        : base(gameRoleApi, userContext, attachmentStorageService, logger)
    {
        m_CardService = cardService;
        m_ApiService = apiService;
        m_CharacterApiService = characterApiService;
        m_ImageUpdaterService = imageUpdaterService;
    }

    protected override async Task<CommandResult> ExecuteCommandAsync(IApplicationContext context, CancellationToken cancellationToken = default)
    {
        var server = Enum.Parse<Server>(context.GetParameter("server")!);
        var region = server.ToRegion();

        var (profile, theaterResult) = await FetchProfileAndPrimaryAsync(
            context.UserId, context.LtUid, context.LToken, Game.Genshin, region,
            uid => m_ApiService.GetAsync(
                new BaseHoYoApiContext(context.UserId, context.LtUid, context.LToken, uid, region), cancellationToken),
            cancellationToken);

        var gameUid = profile.GameUid;

        if (!theaterResult.IsSuccess)
        {
            if (theaterResult.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(theaterResult.ErrorMessage ?? "Cancelled");
            if (theaterResult.StatusCode == StatusCode.Timeout)
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout);
            if (theaterResult.StatusCode == StatusCode.Unauthorized)
            {
                Logger.LogWarning(LogMessage.InvalidLogin, context.UserId);
                return CommandResult.Failure(CommandFailureReason.AuthError,
                    CommandErrorCode.AuthenticationRequired, CommandErrorTarget.ImaginariumTheater);
            }

            Logger.LogError(LogMessage.ApiError, "Theater", context.UserId, gameUid, theaterResult);
            return CommandResult.Failure(CommandFailureReason.ApiError,
                CommandErrorCode.ApiUnavailable, CommandErrorTarget.ImaginariumTheater);
        }

        var outcome = theaterResult.Data;
        if (!outcome.IsAvailable)
        {
            if (outcome.Availability == GameApiAvailability.Locked)
            {
                Logger.LogInformation("Theater is not unlocked for User {UserId} UID {GameUid}", context.UserId,
                    gameUid);
                return CommandResult.Success(EndgameOutcome.Locked(Game.Genshin, profile.GameUid,
                    EndgameMode.ImaginariumTheater));
            }

            Logger.LogInformation(LogMessage.NoClearRecords, "Theater", context.UserId, gameUid);
            return CommandResult.Success(EndgameOutcome.Empty(Game.Genshin, profile.GameUid,
                EndgameMode.ImaginariumTheater));
        }

        // The API envelope can carry tarot card state without any Imaginarium Theater clear record. The Theater
        // command still has nothing to render in that case, so treat it the same as a record without detail data.
        var theaterData = outcome.Payload.Data?.FirstOrDefault();

        if (theaterData is null || !theaterData.HasDetailData)
        {
            Logger.LogInformation(LogMessage.NoClearRecords, "Theater", context.UserId, gameUid);
            return CommandResult.Success(EndgameOutcome.Empty(Game.Genshin, profile.GameUid, EndgameMode.ImaginariumTheater));
        }

        var updateImageTask = theaterData.Detail.RoundsData.SelectMany(x => x.Avatars).DistinctBy(x => x.AvatarId)
            .Select(async x =>
                await m_ImageUpdaterService.UpdateImageAsync(x.ToImageData(), ImageProcessors.AvatarProcessor, cancellationToken));
        var sideAvatarTask =
            ((ItRankAvatar[])
            [
                theaterData.Detail.FightStatistic.MaxDamageAvatar,
                    theaterData.Detail.FightStatistic.MaxDefeatAvatar,
                    theaterData.Detail.FightStatistic.MaxTakeDamageAvatar
            ]).DistinctBy(x => x.AvatarId)
            .Select(async x =>
                await m_ImageUpdaterService.UpdateImageAsync(x.ToImageData(),
                    new ImageProcessorBuilder().Resize(0, 150).Build(), cancellationToken));
        var buffTask = theaterData.Detail.RoundsData.SelectMany(x => x.SplendourBuff!.Buffs)
            .DistinctBy(x => x.Name)
            .Select(async x => await m_ImageUpdaterService.UpdateImageAsync(x.ToImageData(),
                new ImageProcessorBuilder().Build(), cancellationToken));

        var charListResponse = await m_CharacterApiService.GetAllCharactersAsync(
            new GenshinCharacterApiContext(context.UserId, context.LtUid, context.LToken, gameUid, region), cancellationToken);

        if (!charListResponse.IsSuccess || !charListResponse.Data.Any())
        {
            if (charListResponse.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(charListResponse.ErrorMessage ?? "Cancelled");
            if (charListResponse.StatusCode == StatusCode.Timeout)
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout);
            if (charListResponse.IsSuccess)
                Logger.LogError("Theater character list was empty for User {UserId} UID {GameUid}",
                    context.UserId, gameUid);
            else
                Logger.LogError(LogMessage.ApiError, "CharList", context.UserId, gameUid, charListResponse);
            return CommandResult.Failure(CommandFailureReason.ApiError,
                CommandErrorCode.ApiUnavailable, CommandErrorTarget.CharacterList);
        }

        var charList = charListResponse.Data.ToList();

        var constMap = charList.ToDictionary(x => x.Id!.Value, x => x.ActivedConstellationNum!.Value);

        var filename = GetCardFileName("genshin", "theater", "v1", theaterData, profile,
            new { Server = server, ConstMap = new SortedDictionary<int, int>(constMap) });
        if (await AttachmentExistsAsync(filename, cancellationToken))
        {
            return CommandResult.Success(EndgameOutcome.Card(Game.Genshin, profile.GameUid, EndgameMode.ImaginariumTheater,
                StorageReference.Attachment(filename), DateTimeOffset.FromUnixTimeSeconds(long.Parse(theaterData.Schedule.StartTime!)), DateTimeOffset.FromUnixTimeSeconds(long.Parse(theaterData.Schedule.EndTime!))));
        }

        var completed = await Task.WhenAll(updateImageTask.Concat(sideAvatarTask).Concat(buffTask));

        if (completed.Any(x => !x))
        {
            Logger.LogError(LogMessage.ImageUpdateError, "Theater", context.UserId,
                JsonSerializer.Serialize(theaterData));
            return CommandResult.Failure(CommandFailureReason.ApiError, CommandErrorCode.ImageUpdateFailed, CommandErrorTarget.Image);
        }

        var cardContext = new BaseCardGenerationContext<GenshinTheaterInformation>(
            context.UserId, theaterData, profile);
        cardContext.SetParameter("constMap", constMap);
        cardContext.SetParameter("server", server);

        using var card = await m_CardService.GetCardAsync(cardContext, cancellationToken);
        if (!await StoreAttachmentAsync(context.UserId, filename, card, cancellationToken))
        {
            Logger.LogError(LogMessage.AttachmentStoreError, filename, context.UserId);
            return CommandResult.Failure(CommandFailureReason.BotError,
                CommandErrorCode.AttachmentStoreFailed, CommandErrorTarget.Attachment);
        }

        return CommandResult.Success(EndgameOutcome.Card(Game.Genshin, profile.GameUid, EndgameMode.ImaginariumTheater,
                StorageReference.Attachment(filename), DateTimeOffset.FromUnixTimeSeconds(long.Parse(theaterData.Schedule.StartTime!)), DateTimeOffset.FromUnixTimeSeconds(long.Parse(theaterData.Schedule.EndTime!))));
    }
}
