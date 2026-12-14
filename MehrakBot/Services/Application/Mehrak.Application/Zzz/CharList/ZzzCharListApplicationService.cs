using System.Text.Json;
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
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Zzz.Types;
using Mehrak.Infrastructure.User;

namespace Mehrak.Application.Zzz.CharList;

public class ZzzCharListApplicationService : BaseAttachmentApplicationService
{
    private readonly string m_RendererVersion;
    private readonly ICardService<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)> m_CardService;
    private readonly IImageUpdaterService m_ImageUpdaterService;
    private readonly ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext> m_CharacterApi;
    private readonly IApiService<IEnumerable<ZzzBuddyData>, BaseHoYoApiContext> m_BuddyApi;
    private readonly ICharacterCacheService m_CharacterCacheService;


    protected override string CommandName => "CharList";
    protected override string CardName => "Character List";
    public ZzzCharListApplicationService(
        ZzzMetadataProvider metadata,
        ICardService<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)> cardService,
        IImageUpdaterService imageUpdaterService,
        ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext> characterApi,
        IApiService<IEnumerable<ZzzBuddyData>, BaseHoYoApiContext> buddyApi,
        ICharacterCacheService characterCacheService,
        IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
        UserDbContext userContext,
        IAttachmentStorageService attachmentStorageService,
        ILogger<ZzzCharListApplicationService> logger)
        : base(gameRoleApi, userContext, attachmentStorageService, logger)
    {
        m_RendererVersion = $"v2:{metadata.Fingerprint}";
        m_CardService = cardService;
        m_ImageUpdaterService = imageUpdaterService;
        m_CharacterApi = characterApi;
        m_BuddyApi = buddyApi;
        m_CharacterCacheService = characterCacheService;
    }

    protected override async Task<CommandResult> ExecuteCommandAsync(IApplicationContext context, CancellationToken cancellationToken = default)
    {
        var server = Enum.Parse<Server>(context.GetParameter("server")!);
        var region = server.ToRegion();

        var cachedGameUid = await GetCachedGameUidAsync(context.UserId, context.LtUid, Game.ZenlessZoneZero, region, cancellationToken);
        var profileTask = FetchGameProfileAsync(context.UserId, context.LtUid, context.LToken, Game.ZenlessZoneZero,
            region, cancellationToken);

        Task<Result<IEnumerable<ZzzBasicAvatarData>>>? charTask = null;
        Task<Result<IEnumerable<ZzzBuddyData>>>? buddyApiTask = null;
        if (cachedGameUid != null)
        {
            charTask = m_CharacterApi.GetAllCharactersAsync(
                new CharacterApiContext(context.UserId, context.LtUid, context.LToken, cachedGameUid, region), cancellationToken);
            buddyApiTask = m_BuddyApi.GetAsync(
                new BaseHoYoApiContext(context.UserId, context.LtUid, context.LToken, cachedGameUid, region), cancellationToken);
        }

        var profileResult = await profileTask;
        if (!profileResult.IsSuccess)
        {
            if (profileResult.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(profileResult.ErrorMessage ?? "Cancelled");
            if (profileResult.StatusCode == StatusCode.Timeout)
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, CommandErrorTarget.GameProfile);
            Logger.LogWarning(LogMessage.InvalidLogin, context.UserId);
            return CommandResult.Failure(CommandFailureReason.AuthError, CommandErrorCode.AuthenticationRequired, CommandErrorTarget.GameProfile);
        }
        var profile = profileResult.Data;

        var gameUid = profile.GameUid;

        if (cachedGameUid == null)
        {
            await SaveGameUidAsync(context.UserId, context.LtUid, Game.ZenlessZoneZero, region, profile.GameUid, profile.Level, cancellationToken);
            charTask = m_CharacterApi.GetAllCharactersAsync(
                new CharacterApiContext(context.UserId, context.LtUid, context.LToken, profile.GameUid, region), cancellationToken);
            buddyApiTask = m_BuddyApi.GetAsync(
                new BaseHoYoApiContext(context.UserId, context.LtUid, context.LToken, profile.GameUid, region), cancellationToken);
        }

        await Task.WhenAll(charTask!, buddyApiTask!);

        var charResponse = charTask!.Result;
        if (!charResponse.IsSuccess)
        {
            if (charResponse.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(charResponse.ErrorMessage ?? "Cancelled");
            if (charResponse.StatusCode == StatusCode.Timeout)
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, CommandErrorTarget.CharacterList);
            Logger.LogError(LogMessage.ApiError, "Character List", context.UserId, gameUid, charResponse);
            return CommandResult.Failure(CommandFailureReason.ApiError,
                CommandErrorCode.ApiUnavailable, CommandErrorTarget.CharacterList);
        }

        var characters = charResponse.Data;
        _ = m_CharacterCacheService.UpsertCharacters(Game.ZenlessZoneZero,
            characters.Select(x => new CharacterUpsertEntry(x.Name, x.Id)));

        var buddyResponse = buddyApiTask!.Result;
        if (!buddyResponse.IsSuccess)
        {
            if (buddyResponse.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(buddyResponse.ErrorMessage ?? "Cancelled");
            if (buddyResponse.StatusCode == StatusCode.Timeout)
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, CommandErrorTarget.BangbooList);
            Logger.LogError(LogMessage.ApiError, "Bangboo List", context.UserId, gameUid, buddyResponse);
            return CommandResult.Failure(CommandFailureReason.ApiError,
                CommandErrorCode.ApiUnavailable, CommandErrorTarget.BangbooList);
        }

        var buddies = buddyResponse.Data;

        var filename = GetCardFileName("zzz", "char-list", m_RendererVersion, new { Characters = characters, Buddies = buddies },
            profile, new { Server = server });
        if (await AttachmentExistsAsync(filename, cancellationToken))
        {
            return CommandResult.Success(RosterOutcome.Card(Game.ZenlessZoneZero, gameUid, StorageReference.Attachment(filename)));
        }

        var avatarTask = characters.Select(x =>
            m_ImageUpdaterService.UpdateImageAsync(x.ToImageData(), ImageProcessors.AvatarProcessor, cancellationToken));
        var buddyTask = buddies.Select(x =>
            m_ImageUpdaterService.UpdateImageAsync(x.ToImageData(), new ImageProcessorBuilder().Resize(300, 0).Build(), cancellationToken));

        var completed = await Task.WhenAll(avatarTask.Concat(buddyTask));

        if (completed.Any(x => !x))
        {
            Logger.LogError(LogMessage.ImageUpdateError, "CharList", context.UserId,
                $"{JsonSerializer.Serialize(characters)}\n{JsonSerializer.Serialize(buddies)}");
            return CommandResult.Failure(CommandFailureReason.BotError, CommandErrorCode.ImageUpdateFailed, CommandErrorTarget.Image);
        }

        var cardContext = new
            BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
                context.UserId,
                (characters, buddies), profile);
        cardContext.SetParameter("server", server);

        using var card = await m_CardService.GetCardAsync(cardContext, cancellationToken);
        if (!await StoreAttachmentAsync(context.UserId, filename, card, cancellationToken))
        {
            Logger.LogError(LogMessage.AttachmentStoreError, filename, context.UserId);
            return CommandResult.Failure(CommandFailureReason.BotError,
                CommandErrorCode.AttachmentStoreFailed, CommandErrorTarget.Attachment);
        }

        return CommandResult.Success(RosterOutcome.Card(Game.ZenlessZoneZero, gameUid, StorageReference.Attachment(filename)));
    }
}
