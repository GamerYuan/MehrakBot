using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Domain.Card;
using Mehrak.Domain.Character;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.Shared.Utility;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.GameRole;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Zzz.Types;
using Mehrak.Infrastructure.User;

namespace Mehrak.Application.Zzz.Annihilation;

internal readonly record struct AnnihilationAgentStats(int Level, int Rank);

internal sealed class ZzzAnnihilationApplicationService(
    ICardService<ZzzAnnihilationData> cardService,
    IImageUpdaterService imageUpdater,
    IApiService<GameApiResponse<ZzzAnnihilationData>, BaseHoYoApiContext> apiService,
    ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext> characterApi,
    IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
    UserDbContext userContext,
    IAttachmentStorageService attachmentStorage,
    ILogger<ZzzAnnihilationApplicationService> logger)
    : BaseAttachmentApplicationService(gameRoleApi, userContext, attachmentStorage, logger)
{
    protected override string CommandName => "Annihilation";
    protected override string CardName => "Annihilation Simulacrum";

    protected override async Task<CommandResult> ExecuteCommandAsync(IApplicationContext context,
        CancellationToken cancellationToken = default)
    {
        const EndgameMode mode = EndgameMode.AnnihilationSimulacrum;
        var server = Enum.Parse<Server>(context.GetParameter("server")!);
        var region = server.ToRegion();
        var (profile, result) = await FetchProfileAndPrimaryAsync(
            context.UserId, context.LtUid, context.LToken, Game.ZenlessZoneZero, region,
            uid => apiService.GetAsync(
                new BaseHoYoApiContext(context.UserId, context.LtUid, context.LToken, uid, region), cancellationToken),
            cancellationToken);

        if (result.StatusCode == StatusCode.Unauthorized)
            return CommandResult.Failure(CommandFailureReason.AuthError, CommandErrorCode.AuthenticationRequired,
                CommandErrorTarget.AnnihilationSimulacrum);

        if (!result.IsSuccess)
            return HandleApiFailure(result.Error, context.UserId, profile.GameUid, CardName,
                CommandErrorTarget.AnnihilationSimulacrum);

        var outcome = result.Data;
        if (outcome.Availability == GameApiAvailability.Locked)
            return CommandResult.Success(EndgameOutcome.Locked(Game.ZenlessZoneZero, profile.GameUid, mode));

        if (!outcome.IsAvailable)
            return CommandResult.Success(EndgameOutcome.Empty(Game.ZenlessZoneZero, profile.GameUid, mode));

        var data = outcome.Payload;
        var missingIds = data.List.SelectMany(c => c.AvatarList)
            .Where(avatar => avatar.Level == 0).Select(avatar => avatar.Id).ToHashSet();
        var agentStats = new SortedDictionary<int, AnnihilationAgentStats>();
        if (missingIds.Count > 0)
        {
            var roster = await characterApi.GetAllCharactersAsync(
                new CharacterApiContext(context.UserId, context.LtUid, context.LToken, profile.GameUid, region),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (roster.IsSuccess)
            {
                foreach (var agent in roster.Data)
                    if (agent is { Level: > 0 } && missingIds.Contains(agent.Id))
                        agentStats[agent.Id] = new AnnihilationAgentStats(agent.Level, agent.Rank);
            }
        }

        var fileName = GetCardFileName("zzz", "annihilation", "v6", data, profile, agentStats);
        if (!await AttachmentExistsAsync(fileName, cancellationToken))
        {
            var updates = await Task.WhenAll(data.GetImages().Select(asset =>
                imageUpdater.UpdateImageAsync(asset.Image, asset.Processor, cancellationToken)));
            if (updates.Any(success => !success))
                return CommandResult.Failure(CommandFailureReason.ApiError, CommandErrorCode.ImageUpdateFailed,
                    CommandErrorTarget.Image);

            var cardContext = new BaseCardGenerationContext<ZzzAnnihilationData>(context.UserId, data, profile);
            cardContext.SetParameter("agentStats", agentStats);
            await using var card = await cardService.GetCardAsync(cardContext, cancellationToken);
            if (!await StoreAttachmentAsync(context.UserId, fileName, card, cancellationToken))
                return CommandResult.Failure(CommandFailureReason.BotError, CommandErrorCode.AttachmentStoreFailed,
                    CommandErrorTarget.Attachment);
        }

        var timeZone = server.GetTimeZoneInfo();
        return CommandResult.Success(EndgameOutcome.Card(Game.ZenlessZoneZero, profile.GameUid, mode,
            StorageReference.Attachment(fileName),
            DateTimeOffset.FromUnixTimeSeconds(data.StartTime.ToTimestamp(timeZone)),
            DateTimeOffset.FromUnixTimeSeconds(data.EndTime.ToTimestamp(timeZone))));
    }
}
