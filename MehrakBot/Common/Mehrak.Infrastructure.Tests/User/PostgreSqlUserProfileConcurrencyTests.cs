using Mehrak.Domain.Shared.Enums;
using Mehrak.Infrastructure.User;
using Mehrak.Infrastructure.User.Extensions;
using Mehrak.Infrastructure.User.Models;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace Mehrak.Infrastructure.Tests.User;

[TestFixture]
[NonParallelizable]
public class PostgreSqlUserProfileConcurrencyTests
{
    private PostgreSqlContainer m_Container = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        m_Container = new PostgreSqlBuilder("postgres:18.3")
            .WithDatabase("profile_concurrency_tests")
            .WithUsername("profile_tests")
            .WithPassword("profile_tests_password")
            .Build();
        await m_Container.StartAsync();

        await using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown() => await m_Container.DisposeAsync();

    [SetUp]
    public async Task SetUp()
    {
        await using var context = CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "TRUNCATE TABLE \"GameUids\", \"Regions\", \"UserProfiles\", \"Users\" RESTART IDENTITY CASCADE");
        await context.Users.AddAsync(CreateUser());
        await context.SaveChangesAsync();
    }

    [Test]
    public async Task TryCompareAndSwapLTokenAsync_RotationOnIndependentConnectionWins()
    {
        await using var loginContext = CreateContext();
        await using var rotationContext = CreateContext();
        await AssertIndependentConnectionsAsync(loginContext, rotationContext);

        var snapshot = await loginContext.UserProfiles
            .AsNoTracking()
            .SingleAsync(profile => profile.ProfileId == 1);
        var rotation = await rotationContext.UserProfiles
            .SingleAsync(profile => profile.ProfileId == 1);
        rotation.LToken = "rotated-cipher";
        rotation.LastCheckIn = new DateTime(2026, 9, 8, 1, 2, 3, DateTimeKind.Utc);
        await rotationContext.SaveChangesAsync();

        var upgraded = await loginContext.TryCompareAndSwapLTokenAsync(
            snapshot.Id, snapshot.LToken, "legacy-upgrade-cipher");

        var stored = await ReadProfileAsync();
        Assert.Multiple(() =>
        {
            Assert.That(upgraded, Is.False);
            Assert.That(stored.LToken, Is.EqualTo("rotated-cipher"));
            Assert.That(stored.LastCheckIn, Is.EqualTo(rotation.LastCheckIn));
        });
    }

    [Test]
    public async Task TryCompareAndSwapLTokenAsync_TwoIndependentUpgradesOnlyOneWins()
    {
        await using var firstLoginContext = CreateContext();
        await using var secondLoginContext = CreateContext();
        await AssertIndependentConnectionsAsync(firstLoginContext, secondLoginContext);

        var firstSnapshot = await firstLoginContext.UserProfiles
            .AsNoTracking()
            .SingleAsync(profile => profile.ProfileId == 1);
        var secondSnapshot = await secondLoginContext.UserProfiles
            .AsNoTracking()
            .SingleAsync(profile => profile.ProfileId == 1);

        var results = await Task.WhenAll(
            Task.Run(() => firstLoginContext.TryCompareAndSwapLTokenAsync(
                firstSnapshot.Id, firstSnapshot.LToken, "upgrade-one")),
            Task.Run(() => secondLoginContext.TryCompareAndSwapLTokenAsync(
                secondSnapshot.Id, secondSnapshot.LToken, "upgrade-two")));

        var stored = await ReadProfileAsync();
        Assert.Multiple(() =>
        {
            Assert.That(results.Count(result => result), Is.EqualTo(1));
            Assert.That(stored.LToken, Is.AnyOf("upgrade-one", "upgrade-two"));
        });
    }

    [Test]
    public async Task DeleteAndReindexProfilesAsync_PreservesConcurrentStateAndUniqueProfileIds()
    {
        await using var deleteContext = CreateContext();
        await using var updateContext = CreateContext();
        await AssertIndependentConnectionsAsync(deleteContext, updateContext);

        var profiles = await deleteContext.UserProfiles
            .OrderBy(profile => profile.ProfileId)
            .ToListAsync();
        var concurrentUpdate = await updateContext.UserProfiles
            .SingleAsync(profile => profile.ProfileId == 2);
        concurrentUpdate.LToken = "rotated-profile-two";
        concurrentUpdate.LastCheckIn = new DateTime(2026, 9, 8, 4, 5, 6, DateTimeKind.Utc);
        await updateContext.SaveChangesAsync();

        await deleteContext.DeleteAndReindexProfilesAsync(profiles[0], profiles);

        await using var verificationContext = CreateContext();
        var stored = await verificationContext.UserProfiles
            .AsNoTracking()
            .OrderBy(profile => profile.ProfileId)
            .ToListAsync();
        var uniqueIndexCount = await GetUniqueProfileIndexCountAsync(verificationContext);

        Assert.Multiple(() =>
        {
            Assert.That(uniqueIndexCount, Is.EqualTo(1));
            Assert.That(stored.Select(profile => profile.ProfileId), Is.EqualTo([1, 2]));
            Assert.That(stored.Select(profile => profile.ProfileId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(stored[0].LtUid, Is.EqualTo(222));
            Assert.That(stored[0].LToken, Is.EqualTo("rotated-profile-two"));
            Assert.That(stored[0].LastCheckIn, Is.EqualTo(concurrentUpdate.LastCheckIn));
            Assert.That(stored[1].LtUid, Is.EqualTo(333));
            Assert.That(stored[1].LToken, Is.EqualTo("cipher-three"));
        });
    }

    [Test]
    public async Task ConcurrentDeletes_FromIndependentSnapshots_AllowNextProfileAdd()
    {
        await using var firstDeleteContext = CreateContext();
        await using var secondDeleteContext = CreateContext();
        await AssertIndependentConnectionsAsync(firstDeleteContext, secondDeleteContext);

        // Resolve the requested rows before either mutation starts. The row
        // IDs remain stable even though the user-facing ProfileIds are
        // compacted by the first deletion.
        var firstProfiles = await firstDeleteContext.UserProfiles
            .OrderBy(profile => profile.ProfileId)
            .ToListAsync();
        var secondProfiles = await secondDeleteContext.UserProfiles
            .OrderBy(profile => profile.ProfileId)
            .ToListAsync();
        using var snapshotBarrier = new Barrier(2);

        var deleteTasks = new[]
        {
            Task.Run(async () =>
            {
                snapshotBarrier.SignalAndWait();
                return await firstDeleteContext.DeleteAndReindexProfilesAsync(firstProfiles[0]);
            }),
            Task.Run(async () =>
            {
                snapshotBarrier.SignalAndWait();
                return await secondDeleteContext.DeleteAndReindexProfilesAsync(secondProfiles[1]);
            })
        };

        var deletions = await Task.WhenAll(deleteTasks);
        Assert.That(deletions, Has.All.Not.Null);

        await using var addContext = CreateContext();
        var addedProfileId = await addContext.ExecuteUserProfileMutationAsync(
            100,
            async () =>
            {
                addContext.ChangeTracker.Clear();
                var user = await addContext.Users
                    .Include(existing => existing.Profiles)
                    .SingleAsync(existing => existing.Id == 100);
                var profile = new UserProfileModel
                {
                    UserId = user.Id,
                    ProfileId = user.Profiles.Count + 1,
                    LtUid = 444,
                    LToken = "cipher-four"
                };
                user.Profiles.Add(profile);
                await addContext.SaveChangesAsync();
                return profile.ProfileId;
            });

        await using var verificationContext = CreateContext();
        var stored = await verificationContext.UserProfiles
            .AsNoTracking()
            .OrderBy(profile => profile.ProfileId)
            .ToListAsync();

        Assert.Multiple(() =>
        {
            Assert.That(addedProfileId, Is.EqualTo(2));
            Assert.That(stored.Select(profile => profile.ProfileId), Is.EqualTo([1, 2]));
            Assert.That(stored.Select(profile => profile.ProfileId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(stored.Single(profile => profile.LtUid == 444).ProfileId, Is.EqualTo(2));
        });
    }

    [Test]
    public async Task GetAuthenticationUserAsync_DistinguishesMissingUsersAndProfilesAndReadsCurrentCredentials()
    {
        await using var reader = CreateContext();
        await using var writer = CreateContext();
        var profile = await writer.UserProfiles.SingleAsync(p => p.LtUid == 222);

        Assert.That(await reader.GetAuthenticationUserAsync(200, 2), Is.Null);
        var missing = await reader.GetAuthenticationUserAsync(100, 4);
        Assert.That(missing, Is.Not.Null);
        Assert.That(missing.Profiles, Is.Empty);

        var user = await reader.GetAuthenticationUserAsync(100, 2);
        Assert.That(user, Is.Not.Null);
        Assert.That(user.Id, Is.EqualTo(100UL));
        var selected = user.Profiles!.Single();
        Assert.That(selected.Id, Is.EqualTo(profile.Id));
        Assert.That(selected.ProfileId, Is.EqualTo(2));
        Assert.That(selected.LtUid, Is.EqualTo(222UL));
        Assert.That(selected.LToken, Is.EqualTo("cipher-two"));

        profile.LToken = "rotated-cipher";
        await writer.SaveChangesAsync();
        var refreshed = await reader.GetAuthenticationUserAsync(100, 2);
        Assert.That(refreshed!.Profiles!.Single().LToken, Is.EqualTo("rotated-cipher"));
        Assert.That(reader.ChangeTracker.Entries(), Is.Empty);
    }

    [Test]
    public async Task GetGameUidAsync_ScopesStoredValueByUserAccountGameAndRegion()
    {
        await using var context = CreateContext();
        var profiles = await context.UserProfiles.ToDictionaryAsync(profile => profile.LtUid);
        var other = new UserProfileModel { ProfileId = 1, LtUid = 111 };
        context.Users.Add(new UserModel { Id = 200, Timestamp = DateTime.UtcNow, Profiles = [other] });
        context.GameUids.AddRange(
            new ProfileGameUid { UserProfile = other, Game = Game.Genshin, Region = "Asia", GameUid = "other" },
            new ProfileGameUid { UserProfile = profiles[222], Game = Game.Genshin, Region = "Asia", GameUid = "second" },
            new ProfileGameUid { UserProfile = profiles[111], Game = Game.HonkaiStarRail, Region = "Asia", GameUid = "rail" },
            new ProfileGameUid { UserProfile = profiles[111], Game = Game.Genshin, Region = "Europe", GameUid = "eu" },
            new ProfileGameUid { UserProfile = profiles[111], Game = Game.Genshin, Region = "Asia", GameUid = "00123" });
        await context.SaveChangesAsync();

        Assert.That(await context.GetGameUidAsync(100, 111, Game.Genshin, "Asia"), Is.EqualTo("00123"));
        Assert.That(await context.GetGameUidAsync(200, 111, Game.Genshin, "Asia"), Is.EqualTo("other"));
        Assert.That(await context.GetGameUidAsync(200, 222, Game.Genshin, "Asia"), Is.Null);
        Assert.That(await context.GetGameUidAsync(100, 333, Game.Genshin, "Asia"), Is.Null);
        Assert.That(await context.GetGameUidAsync(100, 111, Game.ZenlessZoneZero, "Asia"), Is.Null);
        Assert.That(await context.GetGameUidAsync(100, 111, Game.Genshin, "America"), Is.Null);
    }

    [Test]
    public async Task GetLastUsedRegionAsync_ScopesRegionByProfileRowAndGame()
    {
        await using var context = CreateContext();
        var ids = await context.UserProfiles.ToDictionaryAsync(profile => profile.LtUid, profile => profile.Id);
        context.Regions.AddRange(
            new ProfileRegion { ProfileId = ids[111], Game = Game.Genshin, Region = "Europe" },
            new ProfileRegion { ProfileId = ids[222], Game = Game.HonkaiStarRail, Region = "America" },
            new ProfileRegion { ProfileId = ids[222], Game = Game.Genshin, Region = "Asia" });
        await context.SaveChangesAsync();

        Assert.That(await context.GetLastUsedRegionAsync(ids[222], Game.Genshin), Is.EqualTo("Asia"));
        Assert.That(await context.GetLastUsedRegionAsync(ids[111], Game.Genshin), Is.EqualTo("Europe"));
        Assert.That(await context.GetLastUsedRegionAsync(ids[111], Game.HonkaiStarRail), Is.Null);
        Assert.That(await context.GetLastUsedRegionAsync(ids[333], Game.Genshin), Is.Null);
    }

    [Test]
    public async Task ProfileReads_ReflectChangesCommittedByAnotherContext()
    {
        await using var reader = CreateContext();
        await using var writer = CreateContext();
        var id = (await ReadProfileAsync()).Id;
        var uid = new ProfileGameUid { ProfileId = id, Game = Game.Genshin, Region = "Asia", GameUid = "first" };
        var region = new ProfileRegion { ProfileId = id, Game = Game.Genshin, Region = "Asia" };
        writer.GameUids.Add(uid);
        writer.Regions.Add(region);
        await writer.SaveChangesAsync();

        Assert.That(await reader.GetGameUidAsync(100, 111, Game.Genshin, "Asia"), Is.EqualTo("first"));
        Assert.That(await reader.GetLastUsedRegionAsync(id, Game.Genshin), Is.EqualTo("Asia"));

        uid.GameUid = "second";
        region.Region = "Europe";
        await writer.SaveChangesAsync();

        Assert.That(await reader.GetGameUidAsync(100, 111, Game.Genshin, "Asia"), Is.EqualTo("second"));
        Assert.That(await reader.GetLastUsedRegionAsync(id, Game.Genshin), Is.EqualTo("Europe"));
    }

    [Test]
    public async Task ProfileReads_UseTheCallingContextsModel()
    {
        await using var postgres = CreateContext();
        var profileId = (await ReadProfileAsync()).Id;
        await using var sqlite = new UserDbContext(new DbContextOptionsBuilder<UserDbContext>()
            .UseSqlite("Data Source=:memory:")
            .Options);
        await sqlite.Database.OpenConnectionAsync();
        await sqlite.Database.EnsureCreatedAsync();

        var user = CreateUser();
        var profile = user.Profiles.Single(p => p.LtUid == 111);
        user.Profiles = [profile];
        profile.Id = profileId;
        profile.GameUids.Add(new ProfileGameUid { Game = Game.Genshin, Region = "Asia", GameUid = "00123" });
        profile.LastUsedRegions.Add(new ProfileRegion { Game = Game.Genshin, Region = "Asia" });
        sqlite.Users.Add(user);
        await sqlite.SaveChangesAsync();

        Assert.That((await postgres.GetAuthenticationUserAsync(100, 2))!.Profiles, Is.Not.Empty);
        Assert.That((await sqlite.GetAuthenticationUserAsync(100, 2))!.Profiles, Is.Empty);
        Assert.That(await postgres.GetGameUidAsync(100, 111, Game.Genshin, "Asia"), Is.Null);
        Assert.That(await sqlite.GetGameUidAsync(100, 111, Game.Genshin, "Asia"), Is.EqualTo("00123"));
        Assert.That(await sqlite.GetLastUsedRegionAsync(profileId, Game.Genshin), Is.EqualTo("Asia"));
        Assert.That(await postgres.GetLastUsedRegionAsync(profileId, Game.Genshin), Is.Null);
    }

    [Test]
    public async Task ProfileReads_HonorCancellation()
    {
        await using var context = CreateContext();
        var cancelled = new CancellationToken(canceled: true);

        await Assert.CatchAsync<OperationCanceledException>(() =>
            context.GetGameUidAsync(100, 111, Game.Genshin, "Asia", cancelled));
        await Assert.CatchAsync<OperationCanceledException>(() =>
            context.GetLastUsedRegionAsync(1, Game.Genshin, cancelled));
    }

    private UserDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<UserDbContext>()
            .UseNpgsql(m_Container.GetConnectionString())
            .Options;
        return new UserDbContext(options);
    }

    private async Task<UserProfileModel> ReadProfileAsync()
    {
        await using var context = CreateContext();
        return await context.UserProfiles
            .AsNoTracking()
            .SingleAsync(profile => profile.ProfileId == 1);
    }

    private static async Task AssertIndependentConnectionsAsync(
        UserDbContext firstContext,
        UserDbContext secondContext)
    {
        var backendPids = await Task.WhenAll(
            GetBackendProcessIdAsync(firstContext),
            GetBackendProcessIdAsync(secondContext));
        Assert.That(backendPids[0], Is.Not.EqualTo(backendPids[1]));
    }

    private static async Task<int> GetBackendProcessIdAsync(UserDbContext context)
    {
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT pg_backend_pid()";
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static async Task<int> GetUniqueProfileIndexCountAsync(UserDbContext context)
    {
        await context.Database.OpenConnectionAsync();
        await using var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT COUNT(*)
            FROM pg_indexes
            WHERE schemaname = current_schema()
              AND tablename = 'UserProfiles'
              AND indexname = 'IX_UserProfiles_UserId_ProfileId'
              AND indexdef LIKE '%UNIQUE%'
            """;
        return Convert.ToInt32(await command.ExecuteScalarAsync());
    }

    private static UserModel CreateUser()
    {
        var user = new UserModel
        {
            Id = 100,
            Timestamp = DateTime.UtcNow,
            Profiles =
            [
                new UserProfileModel
                {
                    ProfileId = 1,
                    LtUid = 111,
                    LToken = "cipher-one"
                },
                new UserProfileModel
                {
                    ProfileId = 2,
                    LtUid = 222,
                    LToken = "cipher-two"
                },
                new UserProfileModel
                {
                    ProfileId = 3,
                    LtUid = 333,
                    LToken = "cipher-three"
                }
            ]
        };

        foreach (var profile in user.Profiles)
            profile.UserId = user.Id;

        return user;
    }
}
