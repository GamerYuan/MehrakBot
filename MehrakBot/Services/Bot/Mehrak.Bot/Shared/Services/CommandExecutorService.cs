#region

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Mehrak.Bot.Shared.Abstractions;
using Mehrak.Bot.Shared.Extensions;
using Mehrak.Bot.Shared.Models;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Services;
using Mehrak.Infrastructure.Shared.Storage;
using Mehrak.Infrastructure.User;
using Microsoft.Extensions.Logging;
using NetCord;
using NetCord.Rest;
using NetCord.Services;
using ApplicationService = Mehrak.Domain.Protobuf.ApplicationService;

#endregion

namespace Mehrak.Bot.Shared.Services;

public interface ICommandExecutorService
{
    IInteractionContext Context { get; set; }
    bool ValidateServer { get; set; }
    Dictionary<string, object> Parameters { get; set; }

    Task ExecuteAsync(int profile);

    void AddValidator<TParam>(string paramName, Predicate<TParam> pred, string? errorMessage = null);
}

internal class CommandExecutorService : CommandExecutorServiceBase
{
    private const int MaxConcurrentDownloads = 5;

    // The presenter supplies a fixed set of icon keys. Unrelated icons never wait for each other.
    private static readonly ConditionalWeakTable<IImageRepository, ConcurrentDictionary<string, QueuedImageReader>>
        IconReaders = new();

    private readonly IAttachmentStorageService m_AttachmentService;
    private readonly IImageRepository m_ImageRepository;

    public CommandExecutorService(
        UserDbContext userContext,
        IAuthenticationMiddlewareService authenticationMiddleware,
        IBotMetrics metricsService,
        ApplicationService.ApplicationServiceClient applicationClient,
        IAttachmentStorageService attachmentService,
        IImageRepository imageRepository,
        ILogger<CommandExecutorService> logger
    ) : base(userContext, authenticationMiddleware, metricsService, applicationClient, logger)
    {
        m_AttachmentService = attachmentService;
        m_ImageRepository = imageRepository;
    }

    public override async Task ExecuteAsync(int profile)
    {
        Logger.LogInformation(
            "User {User} used command {Command}",
            Context.Interaction.User.Id, CommandName);

        if (profile <= 0 || profile > 10)
        {
            await Context.Interaction.SendResponseAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithFlags(MessageFlags.Ephemeral | MessageFlags.IsComponentsV2)
                .AddComponents(new TextDisplayProperties("Profile specified is outside of allowed range (1 - 10)"))));
            return;
        }

        var invalid = Validators.Where(x => !x.IsValid(this)).Select(x => x.ErrorMessage);
        if (invalid.Any())
        {
            await Context.Interaction.SendResponseAsync(InteractionCallback.Message(new InteractionMessageProperties()
                .WithFlags(MessageFlags.Ephemeral | MessageFlags.IsComponentsV2)
                .AddComponents(new TextDisplayProperties(
                    $"Error when validating input:\n{string.Join("\n", invalid)}"))));
            return;
        }

        var authResult =
            await AuthenticationMiddleware.GetAuthenticationAsync(new AuthenticationRequest(Context, profile));

        if (authResult.IsSuccess)
        {
            using var observer = MetricsService.ObserveCommandDuration(CommandName);

            if (ValidateServer)
            {
                var server = GetParam<string?>("server");
                var game = GetParam<Game>("game");

                if (server == null)
                {
                    server = await GetLastUsedServerAsync(authResult.User, game, profile);
                    if (server == null)
                    {
                        await authResult.Context.Interaction.SendFollowupMessageAsync(
                            new InteractionMessageProperties().WithContent(
                                    "Server is required for first time use. Please specify the server parameter.")
                                .WithFlags(MessageFlags.Ephemeral));
                        return;
                    }

                    Parameters.Add("server", server);
                }
                else
                {
                    await UpdateLastUsedServerAsync(authResult.User, profile, game, server);
                }
            }

            Stream?[] streams = [];

            try
            {
                var commandResult = await DispatchCommand(CommandName, Context.Interaction.User.Id, authResult.LtUid, authResult.LToken,
                Parameters.Select(x => (x.Key, x.Value)));

                if (commandResult.IsSuccess)
                {
                    var presentation = CommandOutcomePresenter.Present(commandResult.Outcome, Context.Interaction.User.Id);
                    var message = presentation.ToMessage();

                    var attachments = presentation.Attachments.ToArray();
                    var isNotes = commandResult.Outcome is GenshinNotesOutcome or HsrNotesOutcome or ZzzNotesOutcome;
                    streams = new Stream?[attachments.Length];
                    if (attachments.Length == 1)
                        streams[0] = await DownloadAsync(attachments[0], isNotes);
                    else if (attachments.Length > 1)
                    {
                        // Keep ownership by index even when another download fails.
                        await Parallel.ForAsync(0, attachments.Length,
                            new ParallelOptions { MaxDegreeOfParallelism = MaxConcurrentDownloads },
                            async (i, _) => streams[i] = await DownloadAsync(attachments[i], isNotes));
                    }

                    for (var i = 0; i < attachments.Length; i++)
                    {
                        var attachment = attachments[i];
                        if (streams[i] is { } stream)
                        {
                            message.AddAttachments(new AttachmentProperties(attachment.FileName, stream));
                        }
                        else
                        {
                            Logger.LogWarning("Attachment {Attachment} not found for command {Command}",
                                attachment.FileName, CommandName);
                        }
                    }

                    MetricsService.TrackCommand(CommandName, Context.Interaction.User.Id, true);

                    if (IsResponseEphemeral || presentation.IsEphemeral)
                    {
                        await authResult.Context!.Interaction.SendFollowupMessageAsync(message
                            .WithFlags(MessageFlags.IsComponentsV2 | MessageFlags.Ephemeral));
                    }
                    else
                    {
                        await authResult.Context!.Interaction.SendFollowupMessageAsync(
                            new InteractionMessageProperties().WithContent(presentation.EphemeralMessage ??
                                "Command Execution Completed").WithFlags(MessageFlags.Ephemeral));
                        await authResult.Context.Interaction.SendFollowupMessageAsync(message
                            .AddComponents(new ActionRowProperties([
                                new ButtonProperties("remove_card", "Remove", ButtonStyle.Danger)
                            ])));
                    }
                }
                else
                {
                    MetricsService.TrackCommand(CommandName, Context.Interaction.User.Id, false);
                    await authResult.Context!.Interaction.SendFollowupMessageAsync(
                        new InteractionMessageProperties().WithContent(CommandOutcomePresenter.SafeErrorText(commandResult.Error))
                            .WithFlags(MessageFlags.Ephemeral));
                }
            }
            catch (Exception e)
            {
                MetricsService.TrackCommand(CommandName, Context.Interaction.User.Id, false);
                Logger.LogError(e, "Error executing command {Command} for user {User}", CommandName,
                    Context.Interaction.User.Id);
                await authResult.Context!.Interaction.SendFollowupMessageAsync(
                    new InteractionMessageProperties().WithContent(
                            "An unexpected error occurred while executing the command. Please try again later.")
                        .WithFlags(MessageFlags.Ephemeral));
            }
            finally
            {
                foreach (var stream in streams)
                    stream?.Dispose();
            }
        }
        else if (authResult.Status == AuthStatus.Failure)
        {
            MetricsService.TrackCommand(CommandName, Context.Interaction.User.Id, false);
            await authResult.Context!.Interaction.SendFollowupMessageAsync(
                new InteractionMessageProperties().WithContent(authResult.ErrorMessage)
                    .WithFlags(MessageFlags.Ephemeral));
        }
        else if (authResult.Status == AuthStatus.NotFound)
        {
            MetricsService.TrackCommand(CommandName, Context.Interaction.User.Id, false);
            var message = new InteractionMessageProperties().WithContent(authResult.ErrorMessage)
                .WithFlags(MessageFlags.Ephemeral);
            if (authResult.ResponsePhase == AuthenticationResponsePhase.Followup)
                await authResult.Context!.Interaction.SendFollowupMessageAsync(message);
            else
                await authResult.Context!.Interaction.SendResponseAsync(InteractionCallback.Message(message));
        }
    }

    private async Task<Stream?> DownloadAsync(IPresentationAttachment attachment, bool isNotes)
    {
        var key = attachment.StorageFileName ?? attachment.FileName;
        if (attachment.SourceType != Domain.Command.Models.AttachmentSourceType.ImageStorage)
            return (await m_AttachmentService.DownloadAsync(key))?.Content;

        try
        {
            if (!isNotes)
                return await m_ImageRepository.DownloadFileToStreamAsync(key);

            var readers = IconReaders.GetOrCreateValue(m_ImageRepository);
            var reader = readers.GetOrAdd(key, static (_, repo) =>
                new QueuedImageReader(repo, maxConcurrency: 1, limitFallbackDownloads: false), m_ImageRepository);
            return await reader.OpenAsync(key);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Failed to download image {FileName} from ImageRepository", key);
            return null;
        }
    }
}
