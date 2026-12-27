#region

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Utility;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.GameRole;
using Mehrak.GameApi.Shared;
using Mehrak.Infrastructure.User;
using Mehrak.Infrastructure.User.Models;
using Microsoft.EntityFrameworkCore;

#endregion

namespace Mehrak.Application.Shared.Services;

public abstract class BaseApplicationService : IApplicationService
{
    private readonly IApiService<GameProfileDto, GameRoleApiContext> m_GameRoleApi;
    private readonly UserDbContext m_UserContext;
    protected readonly ILogger<BaseApplicationService> Logger;

    protected virtual string CommandName => "Undefined";

    protected BaseApplicationService(IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
        UserDbContext userContext,
        ILogger<BaseApplicationService> logger)
    {
        m_GameRoleApi = gameRoleApi;
        m_UserContext = userContext;
        Logger = logger;
    }

    public virtual async Task<CommandResult> ExecuteAsync(IApplicationContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            return await ExecuteCommandAsync(context, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return CommandResult.Failure(CommandFailureReason.Cancelled, CommandErrorCode.Cancelled, CommandErrorTarget.None);
        }
        catch (OperationCanceledException)
        {
            return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, CommandErrorTarget.None);
        }
        catch (UnauthorizedAccessException)
        {
            return CommandResult.Failure(CommandFailureReason.AuthError, CommandErrorCode.AuthenticationRequired, CommandErrorTarget.GameProfile);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, LogMessage.UnknownError, CommandName, context.UserId, ex.Message);
            return CommandResult.Failure(CommandFailureReason.Unknown, CommandErrorCode.Unknown, CommandErrorTarget.None);
        }
    }

    protected abstract Task<CommandResult> ExecuteCommandAsync(IApplicationContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the cached GameUid for the given user/game/region from the database, or null if not cached.
    /// GameUid never changes per LtUid+Game+Region so it's safe to cache.
    /// Callers can use this to start the primary API call in parallel with FetchGameProfileAsync.
    /// </summary>
    protected async Task<string?> GetCachedGameUidAsync(ulong userId, ulong ltuid, Game game, string region,
        CancellationToken cancellationToken = default)
    {
        var serverRegion = GameEnumExtensions.RegionToServerString(game, region);

        var entry = await m_UserContext.UserProfiles
            .Where(p => p.UserId == (long)userId && p.LtUid == (long)ltuid)
            .SelectMany(p => p.GameUids)
            .Where(g => g.Game == game && g.Region == serverRegion)
            .Select(g => g.GameUid)
            .FirstOrDefaultAsync(cancellationToken);

        return string.IsNullOrEmpty(entry) ? null : entry;
    }

    protected async Task<Result<GameProfileDto>> FetchGameProfileAsync(ulong userId, ulong ltuid, string ltoken,
        Game game, string region, CancellationToken cancellationToken = default)
    {
        var gameProfileResult =
            await m_GameRoleApi.GetAsync(new GameRoleApiContext(userId, ltuid, ltoken, game, region), cancellationToken);
        if (!gameProfileResult.IsSuccess)
        {
            if (gameProfileResult.StatusCode is StatusCode.Cancelled or StatusCode.Timeout)
                return Result<GameProfileDto>.Failure(gameProfileResult.StatusCode, gameProfileResult.ErrorMessage);

            Logger.LogError(
                "Failed to fetch game profile for User {UserId}, Game {Game}, Region {Region}, Result {StatusCode}",
                userId, game, region, gameProfileResult.StatusCode);
            return Result<GameProfileDto>.Failure(StatusCode.Unauthorized);
        }

        return Result<GameProfileDto>.Success(gameProfileResult.Data);
    }

    protected async Task SaveGameUidAsync(ulong userId, ulong ltuid, Game game, string region, string gameUid,
        int level, CancellationToken cancellationToken = default)
    {
        var serverRegion = GameEnumExtensions.RegionToServerString(game, region);

        var profile = await m_UserContext.UserProfiles
            .Where(p => p.UserId == (long)userId && p.LtUid == (long)ltuid)
            .Select(p => new { p.Id })
            .FirstOrDefaultAsync(cancellationToken);

        if (profile == null) return;

        m_UserContext.GameUids.Add(new ProfileGameUid
        {
            ProfileId = profile.Id,
            Game = game,
            Region = serverRegion,
            GameUid = gameUid,
            Level = level
        });

        try
        {
            await m_UserContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e)
        {
            Logger.LogError(e,
                "Failed to save GameUid for User {UserId}, LtUid {LtUid}, Game {Game}, GameUid {GameUid}",
                userId, ltuid, game, gameUid);
        }
    }

    /// <summary>
    /// Fetches the game profile and a primary API result in parallel when a cached GameUid is available.
    /// On first use (no cached GameUid), fetches profile sequentially, saves the GameUid, then fetches primary.
    /// Throws OperationCanceledException on cancelled/timeout, UnauthorizedAccessException on auth failure.
    /// </summary>
    protected async Task<(GameProfileDto Profile, Result<T> Primary)> FetchProfileAndPrimaryAsync<T>(
        ulong userId, ulong ltuid, string ltoken, Game game, string region,
        Func<string, Task<Result<T>>> primaryFetch,
        CancellationToken cancellationToken = default)
    {
        var cachedGameUid = await GetCachedGameUidAsync(userId, ltuid, game, region, cancellationToken);
        var profileTask = FetchGameProfileAsync(userId, ltuid, ltoken, game, region, cancellationToken);

        Task<Result<T>>? primaryTask = null;
        if (cachedGameUid != null)
        {
            primaryTask = primaryFetch(cachedGameUid);
        }

        var profileResult = await profileTask;
        if (!profileResult.IsSuccess)
        {
            if (profileResult.StatusCode == StatusCode.Cancelled)
                throw new OperationCanceledException(profileResult.ErrorMessage ?? "Cancelled");
            if (profileResult.StatusCode == StatusCode.Timeout)
                throw new OperationCanceledException(profileResult.ErrorMessage ?? "Timeout");
            Logger.LogWarning(LogMessage.InvalidLogin, userId);
            throw new UnauthorizedAccessException();
        }

        var profile = profileResult.Data;

        if (cachedGameUid == null)
        {
            await SaveGameUidAsync(userId, ltuid, game, region, profile.GameUid, profile.Level, cancellationToken);
            primaryTask = primaryFetch(profile.GameUid);
        }

        var primaryResult = await primaryTask!;
        return (profile, primaryResult);
    }

    /// <summary>
    /// Maps a failed API result to a command result: cancellation is rethrown for the caller's base catch, a timeout
    /// returns a timeout (optionally naming the caller's target), and other failures are logged with sanitized
    /// diagnostics and reported as an unavailable API.
    /// </summary>
    protected CommandResult HandleApiFailure(ResultFailure failure, ulong userId, string gameUid, string dataType,
        CommandErrorTarget target, bool includeTargetOnTimeout = false)
    {
        ArgumentNullException.ThrowIfNull(failure);

        if (failure.StatusCode == StatusCode.Cancelled)
            throw new OperationCanceledException(failure.ErrorMessage ?? "Cancelled");
        if (failure.StatusCode == StatusCode.Timeout)
            return includeTargetOnTimeout
                ? CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, target)
                : CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout);

        Logger.LogError(LogMessage.ApiFailure, dataType, userId, gameUid, failure.StatusCode.ToString(),
            GameApiLog.Endpoint(failure.RequestUri), GameApiLog.FailureMessage(failure.ErrorMessage));
        return CommandResult.Failure(CommandFailureReason.ApiError, CommandErrorCode.ApiUnavailable, target);
    }
}

public abstract class BaseAttachmentApplicationService : BaseApplicationService
{
    private readonly IAttachmentStorageService m_AttachmentStorageService;

    protected virtual string CardName => "Undefined";

    protected BaseAttachmentApplicationService(
        IApiService<GameProfileDto, GameRoleApiContext> gameRoleApi,
        UserDbContext userContext,
        IAttachmentStorageService attachmentStorageService,
        ILogger<BaseAttachmentApplicationService> logger) : base(gameRoleApi, userContext, logger)
    {
        m_AttachmentStorageService = attachmentStorageService;
    }

    public override async Task<CommandResult> ExecuteAsync(IApplicationContext context, CancellationToken cancellationToken = default)
    {
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return await ExecuteCommandAsync(context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return CommandResult.Failure(CommandFailureReason.Cancelled, CommandErrorCode.Cancelled, CommandErrorTarget.None);
            }
            catch (OperationCanceledException)
            {
                return CommandResult.Failure(CommandFailureReason.Timeout, CommandErrorCode.Timeout, CommandErrorTarget.None);
            }
            catch (ImageNotFoundException ex)
            {
                Logger.LogError(ex, "Image not found for User {UserId}, Command {CommandName}: {Message}",
                    context.UserId, CommandName, ex.Message);
                if (attempt == 3)
                {
                    return CommandResult.Failure(CommandFailureReason.BotError, CommandErrorCode.ImageUpdateFailed, CommandErrorTarget.Image);
                }
                continue;
            }
            catch (CommandException ex)
            {
                Logger.LogError(ex, "Command error for User {UserId}, Command {CommandName}: {Message}",
                    context.UserId, CommandName, ex.Message);
                return CommandResult.Failure(CommandFailureReason.BotError, CommandErrorCode.Unknown, CommandErrorTarget.None);
            }
            catch (UnauthorizedAccessException)
            {
                return CommandResult.Failure(CommandFailureReason.AuthError, CommandErrorCode.AuthenticationRequired, CommandErrorTarget.GameProfile);
            }
            catch (Exception ex)
            {
                Logger.LogError(ex, LogMessage.UnknownError, CommandName, context.UserId, ex.Message);
                return CommandResult.Failure(CommandFailureReason.Unknown, CommandErrorCode.Unknown, CommandErrorTarget.None);
            }
        }
        Logger.LogError("Failed to execute command {CommandName} for User {UserId} after 3 attempts", CommandName, context.UserId);
        return CommandResult.Failure(CommandFailureReason.Unknown, CommandErrorCode.Unknown, CommandErrorTarget.None);
    }

    protected static string GetFileName(string serializedData, string extension, string gameUid, string? extraData = null)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes(gameUid + "_"));
        hash.AppendData(Encoding.UTF8.GetBytes(serializedData ?? string.Empty));
        if (extraData != null)
            hash.AppendData(Encoding.UTF8.GetBytes("_" + extraData));
        return $"{Convert.ToHexStringLower(hash.GetHashAndReset())}.{extension}";
    }

    protected static string GetCardFileName<TData>(
        string game,
        string mode,
        string rendererVersion,
        TData data,
        GameProfileDto profile,
        object? effectiveInputs = null)
    {
        var fingerprint = new CardRenderFingerprint<TData>(
            SchemaVersion: 1,
            Game: game,
            Mode: mode,
            RendererVersion: rendererVersion,
            GameUid: profile.GameUid,
            Nickname: profile.Nickname,
            Level: profile.Level,
            Data: data,
            EffectiveInputs: effectiveInputs);

        // Hash the existing UID_JSON format without materializing the full payload on cache hits.
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        stream.Write(Encoding.UTF8.GetBytes(profile.GameUid + "_"));
        JsonSerializer.Serialize(stream, fingerprint);
        stream.FlushFinalBlock();
        return $"{Convert.ToHexStringLower(hash.Hash!)}.jpg";
    }

    protected async Task<bool> StoreAttachmentAsync(
        ulong userId,
        string storageFileName,
        Stream fileStream,
        CancellationToken cancellationToken = default)
    {
        var uploadResult = await m_AttachmentStorageService.StoreAsync(storageFileName, fileStream, cancellationToken);
        if (!uploadResult)
        {
            Logger.LogError("Failed to upload attachment for User {UserId}, FileName {FileName}, Result {@Result}",
                userId, storageFileName, uploadResult);
            return false;
        }
        return true;
    }

    protected async Task<bool> AttachmentExistsAsync(
        string storageFileName,
        CancellationToken cancellationToken = default)
    {
        return await m_AttachmentStorageService.ExistsAsync(storageFileName, cancellationToken);
    }
}

internal sealed record CardRenderFingerprint<TData>(
    int SchemaVersion,
    string Game,
    string Mode,
    string RendererVersion,
    string GameUid,
    string Nickname,
    int Level,
    TData Data,
    object? EffectiveInputs);
