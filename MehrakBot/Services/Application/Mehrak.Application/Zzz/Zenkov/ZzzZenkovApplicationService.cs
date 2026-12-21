using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Card;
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

namespace Mehrak.Application.Zzz.Zenkov;

internal sealed class ZzzZenkovApplicationService(
    ICardService<ZenkovCardData> cardService,
    IImageUpdaterService imageUpdater,
    IApiService<GameApiResponse<ZzzZenkovData>, BaseHoYoApiContext> apiService,
    IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
    UserDbContext userContext,
    IAttachmentStorageService attachmentStorage,
    ILogger<ZzzZenkovApplicationService> logger)
    : BaseAttachmentApplicationService(gameRoleApi, userContext, attachmentStorage, logger)
{
    protected override string CommandName => "Zenkov";
    protected override string CardName => "Enigma of the Labyrinth";

    protected override async Task<CommandResult> ExecuteCommandAsync(IApplicationContext context,
        CancellationToken cancellationToken = default)
    {
        const EndgameMode mode = EndgameMode.ZenkovAbstract;
        var server = Enum.Parse<Server>(context.GetParameter("server")!);
        var region = server.ToRegion();
        var (profile, result) = await FetchProfileAndPrimaryAsync(
            context.UserId, context.LtUid, context.LToken, Game.ZenlessZoneZero, region,
            uid => apiService.GetAsync(
                new BaseHoYoApiContext(context.UserId, context.LtUid, context.LToken, uid, region), cancellationToken),
            cancellationToken);

        if (result.StatusCode == StatusCode.Unauthorized)
            return CommandResult.Failure(CommandFailureReason.AuthError, CommandErrorCode.AuthenticationRequired,
                CommandErrorTarget.ZenkovAbstract);

        if (!result.IsSuccess)
            return HandleApiFailure(result.Error, context.UserId, profile.GameUid, CardName,
                CommandErrorTarget.ZenkovAbstract);

        var outcome = result.Data;
        if (outcome.Availability == GameApiAvailability.Locked)
            return CommandResult.Success(EndgameOutcome.Locked(Game.ZenlessZoneZero, profile.GameUid, mode));

        if (!outcome.IsAvailable)
            return CommandResult.Success(EndgameOutcome.Empty(Game.ZenlessZoneZero, profile.GameUid, mode));

        var data = ZenkovCardData.From(outcome.Payload);
        var fileName = GetCardFileName("zzz", "zenkov", "v4", data, profile);
        if (!await AttachmentExistsAsync(fileName, cancellationToken))
        {
            foreach (var batch in data.Images().Chunk(8))
            {
                var updates = await Task.WhenAll(batch.Select(image =>
                    imageUpdater.UpdateImageAsync(image, ImageProcessors.None, cancellationToken)));
                if (updates.Any(success => !success))
                    return CommandResult.Failure(CommandFailureReason.ApiError, CommandErrorCode.ImageUpdateFailed,
                        CommandErrorTarget.Image);
            }

            var cardContext = new BaseCardGenerationContext<ZenkovCardData>(context.UserId, data, profile);
            await using var card = await cardService.GetCardAsync(cardContext, cancellationToken);
            if (!await StoreAttachmentAsync(context.UserId, fileName, card, cancellationToken))
                return CommandResult.Failure(CommandFailureReason.BotError, CommandErrorCode.AttachmentStoreFailed,
                    CommandErrorTarget.Attachment);
        }

        return CommandResult.Success(EndgameOutcome.Card(Game.ZenlessZoneZero, profile.GameUid, mode,
            StorageReference.Attachment(fileName)));
    }
}
