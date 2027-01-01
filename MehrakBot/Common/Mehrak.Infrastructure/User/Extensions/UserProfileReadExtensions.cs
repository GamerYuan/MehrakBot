using System.Runtime.CompilerServices;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Mehrak.Infrastructure.User.Extensions;

public static class UserProfileReadExtensions
{
    // EF compiled queries are tied to a single model. Cache the delegates, never the profile data.
    private static readonly ConditionalWeakTable<IModel, Queries> QueriesByModel = new();

    public static Task<UserDto?> GetAuthenticationUserAsync(this UserDbContext context, long userId, int profileId) =>
        QueriesByModel.GetOrCreateValue(context.Model).AuthenticationUser(context, userId, profileId);

    public static Task<string?> GetLastUsedRegionAsync(this UserDbContext context, long profileId, Game game,
        CancellationToken cancellationToken = default) =>
        QueriesByModel.GetOrCreateValue(context.Model).LastRegion(context, profileId, game, cancellationToken);

    public static Task<string?> GetGameUidAsync(this UserDbContext context, long userId, long ltUid, Game game,
        string region, CancellationToken cancellationToken = default) =>
        QueriesByModel.GetOrCreateValue(context.Model).GameUid(context, userId, ltUid, game, region, cancellationToken);

    private sealed class Queries
    {
        public readonly Func<UserDbContext, long, int, Task<UserDto?>> AuthenticationUser =
            EF.CompileAsyncQuery((UserDbContext db, long userId, int profileId) =>
                db.Users.AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => new UserDto
                    {
                        Id = (ulong)u.Id,
                        Profiles = u.Profiles.Where(p => p.ProfileId == profileId).Select(p => new UserProfileDto
                        {
                            Id = p.Id,
                            ProfileId = p.ProfileId,
                            LtUid = (ulong)p.LtUid,
                            LToken = p.LToken
                        }).ToList()
                    }).FirstOrDefault());

        public readonly Func<UserDbContext, long, Game, CancellationToken, Task<string?>> LastRegion =
            EF.CompileAsyncQuery((UserDbContext db, long profileId, Game game, CancellationToken token) =>
                db.Regions.AsNoTracking()
                    .Where(x => x.ProfileId == profileId && x.Game == game)
                    .Select(x => x.Region)
                    .FirstOrDefault());

        public readonly Func<UserDbContext, long, long, Game, string, CancellationToken, Task<string?>> GameUid =
            EF.CompileAsyncQuery((UserDbContext db, long userId, long ltUid, Game game, string region, CancellationToken token) =>
                db.UserProfiles
                    .Where(p => p.UserId == userId && p.LtUid == ltUid)
                    .SelectMany(p => p.GameUids)
                    .Where(g => g.Game == game && g.Region == region)
                    .Select(g => g.GameUid)
                    .FirstOrDefault());
    }
}
