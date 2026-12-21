using System.Text.Json;
using System.Text.Json.Nodes;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Annihilation;
using Mehrak.Domain.Card;
using Mehrak.Domain.Character;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Image;
using Mehrak.Domain.Image.Abstractions;
using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Abstractions;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.GameRole;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Zzz.Types;
using Mehrak.Infrastructure.User;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Mehrak.Application.Tests.Zzz.Annihilation;

[TestFixture]
public class ZzzAnnihilationApplicationServiceTests
{
    [Test]
    public async Task ExecuteAsync_PrimaryApiRejectsCookies_RequiresAuthentication()
    {
        var api = new Mock<IApiService<GameApiResponse<ZzzAnnihilationData>, BaseHoYoApiContext>>();
        api.Setup(x => x.GetAsync(It.IsAny<BaseHoYoApiContext>()))
            .ReturnsAsync(Result<GameApiResponse<ZzzAnnihilationData>>.Failure(StatusCode.Unauthorized));
        var profile = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        profile.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(new GameProfileDto { GameUid = "123" }));
        using var db = new TestDbContextFactory();
        await using var users = db.CreateDbContext<UserDbContext>();
        var service = new ZzzAnnihilationApplicationService(
            Mock.Of<ICardService<ZzzAnnihilationData>>(), Mock.Of<IImageUpdaterService>(), api.Object,
            Mock.Of<ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext>>(),
            profile.Object, users, Mock.Of<IAttachmentStorageService>(), NullLogger<ZzzAnnihilationApplicationService>.Instance);
        var context = Mock.Of<IApplicationContext>(c => c.GetParameter("server") == "Asia" && c.LToken == "test-token");

        var result = await service.ExecuteAsync(context);

        Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.AuthError));
        Assert.That(result.Error, Is.EqualTo(new CommandError(CommandErrorCode.AuthenticationRequired,
            CommandErrorTarget.AnnihilationSimulacrum)));
    }

    [TestCase(true, 3, 2)]
    [TestCase(false, 0, 1)]
    public async Task ExecuteAsync_UsesServerCycleAndCachesOnlyEffectiveAgentStats(bool missingStats,
        int expectedLookups, int expectedCards)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz", "Annihilation_TestData_1.json");
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        if (missingStats)
        {
            foreach (var avatar in fixture["list"]!.AsArray().SelectMany(c => c!["avatar_list"]!.AsArray()))
            {
                avatar!["level"] = 0;
                avatar["rank"] = 0;
            }
        }

        var api = new Mock<IApiService<GameApiResponse<ZzzAnnihilationData>, BaseHoYoApiContext>>();
        api.SetupSequence(x => x.GetAsync(It.Is<BaseHoYoApiContext>(c => c.Region == "prod_gf_jp" && c.GameUid == "123")))
            .ReturnsAsync(Available(fixture, 120))
            .ReturnsAsync(Available(fixture, 119))
            .ReturnsAsync(Available(fixture, 118));
        var characters = new Mock<ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext>>();
        characters.SetupSequence(x => x.GetAllCharactersAsync(
                It.Is<CharacterApiContext>(c => c.GameUid == "123" && c.Region == "prod_gf_jp")))
            .ReturnsAsync(Roster(2, 0))
            .ReturnsAsync(Roster(2, 1))
            .ReturnsAsync(Roster(3, 1));
        var profile = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        profile.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(new GameProfileDto { GameUid = "123" }));
        var images = new Mock<IImageUpdaterService>();
        images.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>())).ReturnsAsync(true);
        var renders = new List<ICardGenerationContext<ZzzAnnihilationData>>();
        var renderer = new Mock<ICardService<ZzzAnnihilationData>>();
        renderer.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzAnnihilationData>>()))
            .Callback<ICardGenerationContext<ZzzAnnihilationData>, CancellationToken>((card, _) => renders.Add(card))
            .ReturnsAsync(() => new MemoryStream([1]));
        var keys = new HashSet<string>();
        var storage = new Mock<IAttachmentStorageService>();
        storage.Setup(x => x.ExistsAsync(It.IsAny<string>()))
            .ReturnsAsync((string key, CancellationToken _) => keys.Contains(key));
        storage.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>()))
            .ReturnsAsync((string key, Stream _, CancellationToken _) => keys.Add(key));

        using var db = new TestDbContextFactory();
        await using var users = db.CreateDbContext<UserDbContext>();
        var service = new ZzzAnnihilationApplicationService(renderer.Object, images.Object, api.Object, characters.Object, profile.Object,
            users, storage.Object, NullLogger<ZzzAnnihilationApplicationService>.Instance);
        var context = Mock.Of<IApplicationContext>(c => c.GetParameter("server") == "Asia" && c.LToken == "test-token");

        var first = await service.ExecuteAsync(context);
        var second = await service.ExecuteAsync(context);

        Assert.That(first.Outcome, Is.TypeOf<EndgameOutcome>());
        var outcome = (EndgameOutcome)first.Outcome!;
        Assert.That(outcome.Mode, Is.EqualTo(EndgameMode.AnnihilationSimulacrum));
        Assert.That(outcome.CycleStart, Is.EqualTo(new DateTimeOffset(2026, 10, 20, 22, 0, 0, TimeSpan.Zero)));
        Assert.That(outcome.CycleEnd, Is.EqualTo(new DateTimeOffset(2027, 1, 12, 21, 59, 59, TimeSpan.Zero)));
        Assert.That(outcome.Image, Is.EqualTo(StorageReference.Attachment(keys.Single())));
        Assert.That(second.Outcome, Is.EqualTo(outcome));
        var third = await service.ExecuteAsync(context);
        Assert.That(third.IsSuccess, Is.True);
        Assert.That(keys, Has.Count.EqualTo(expectedCards));
        Assert.That(renders, Has.Count.EqualTo(expectedCards));
        characters.Verify(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()), Times.Exactly(expectedLookups));
        foreach (var name in new[] { "zzz/avatar_1091.png", "zzz/avatar_1011.png" })
            images.Verify(x => x.UpdateImageAsync(It.Is<IImageData>(i => i.Name == name),
                It.IsAny<IImageProcessor>()), Times.Exactly(expectedCards));

        if (missingStats)
        {
            var stats = renders.Last().GetParameter<IReadOnlyDictionary<int, AnnihilationAgentStats>>("agentStats");
            Assert.That(stats![1091], Is.EqualTo(new AnnihilationAgentStats(60, 3)));
        }
    }

    private static Result<IEnumerable<ZzzBasicAvatarData>> Roster(int rank, int unrelatedRank)
    {
        static ZzzBasicAvatarData Agent(int id, int rank) => new()
        {
            Id = id, Level = 60, Rank = rank, Rarity = "S", Name = "", FullName = "", CampName = "",
            GroupIconPath = "", HollowIconPath = "", RoleSquareUrl = "", AwakenState = ""
        };
        return Result<IEnumerable<ZzzBasicAvatarData>>.Success([Agent(1091, rank), Agent(1011, 0), Agent(1001, unrelatedRank)]);
    }

    private static Result<GameApiResponse<ZzzAnnihilationData>> Available(JsonNode fixture, int refreshTime)
    {
        fixture["refresh_time"] = refreshTime;
        return Result<GameApiResponse<ZzzAnnihilationData>>.Success(
            GameApiResponse<ZzzAnnihilationData>.Available(fixture.Deserialize<ZzzAnnihilationData>()!));
    }
}
