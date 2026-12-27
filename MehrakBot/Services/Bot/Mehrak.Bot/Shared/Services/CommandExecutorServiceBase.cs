#region

using Mehrak.Bot.Shared.Abstractions;
using Mehrak.Bot.Shared.Models;
using Mehrak.Domain.Command.Extensions;
using Mehrak.Domain.Protobuf;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.Infrastructure.User;
using Mehrak.Infrastructure.User.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetCord.Services;

#endregion

namespace Mehrak.Bot.Shared.Services;

internal abstract class CommandExecutorServiceBase : ICommandExecutorService
{
    public IInteractionContext Context { get; set; } = default!;
    public bool ValidateServer { get; set; } = true;
    internal virtual string CommandName { get; set; } = string.Empty;
    internal bool IsResponseEphemeral { get; set; } = false;
    public Dictionary<string, object> Parameters { get; set; } = [];

    protected readonly List<ParamValidator> Validators = [];
    private readonly UserDbContext m_UserContext;
    protected readonly IAuthenticationMiddlewareService AuthenticationMiddleware;
    protected readonly IBotMetrics MetricsService;
    protected readonly ILogger<CommandExecutorServiceBase> Logger;
    private readonly ApplicationService.ApplicationServiceClient m_ApplicationClient;

    protected CommandExecutorServiceBase(
        UserDbContext userContext,
        IAuthenticationMiddlewareService authenticationMiddleware,
        IBotMetrics metricsService,
        ApplicationService.ApplicationServiceClient applicationClient,
        ILogger<CommandExecutorServiceBase> logger)
    {
        m_UserContext = userContext;
        AuthenticationMiddleware = authenticationMiddleware;
        MetricsService = metricsService;
        m_ApplicationClient = applicationClient;
        Logger = logger;
    }

    public void AddValidator<TParam>(string paramName, Predicate<TParam> pred, string? errorMessage = null)
    {
        Validators.Add(new ParamValidator<TParam>(paramName, pred, errorMessage));
    }

    public abstract Task ExecuteAsync(int profile);

    protected async Task<Domain.Command.Models.CommandResult> DispatchCommand(
        string commandName,
        ulong discordUserId,
        ulong ltUid,
        string lToken,
        IEnumerable<(string Key, object Value)> parameters,
        CancellationToken cancellationToken = default)
    {
        var request = ProtobufMappingExtensions.ToExecuteRequest(commandName, discordUserId, ltUid, lToken, parameters);
        var response = await m_ApplicationClient.ExecuteCommandAsync(request, cancellationToken: cancellationToken)
            .ConfigureAwait(false);

        return response.ToDomain();
    }

    protected async Task<string?> GetLastUsedServerAsync(UserDto user, Game game, int profileId)
    {
        var profile = user.Profiles?.FirstOrDefault(x => x.ProfileId == profileId);
        if (profile == null) return null;

        return await m_UserContext.Regions
            .AsNoTracking()
            .Where(x => x.ProfileId == profile.Id && x.Game == game)
            .Select(x => x.Region)
            .FirstOrDefaultAsync();
    }

    protected async Task UpdateLastUsedServerAsync(UserDto user, int profileId, Game game, string server)
    {
        var profile = user.Profiles?.FirstOrDefault(x => x.ProfileId == profileId);
        if (profile == null) return;

        // Compare the stored value even when this context already tracks the region.
        var region = await m_UserContext.Regions
            .AsTracking()
            .Where(x => x.ProfileId == profile.Id && x.Game == game)
            .Select(x => new { Entity = x, x.Region })
            .FirstOrDefaultAsync();

        if (region?.Region == server) return;

        try
        {
            if (region == null)
            {
                await m_UserContext.Regions.AddAsync(new ProfileRegion()
                {
                    ProfileId = profile.Id,
                    Game = game,
                    Region = server
                });
            }
            else
            {
                region.Entity.Region = server;
                m_UserContext.Entry(region.Entity).Property(x => x.Region).IsModified = true;
            }

            await m_UserContext.SaveChangesAsync();
        }
        catch (DbUpdateException e)
        {
            Logger.LogError(e, "Failed to update last used server for user {UserId}, profile {ProfileId}, game {Game}",
                user.Id, profileId, game);
        }
    }

    protected TParam? GetParam<TParam>(string key)
    {
        return Parameters.TryGetValue(key, out var value) && value is TParam tValue ? tValue : default;
    }
}
