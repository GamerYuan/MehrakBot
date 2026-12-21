using System.Text.Json;
using System.Text.Json.Nodes;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Annihilation;
using Mehrak.Domain.Card;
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
            profile.Object, users, Mock.Of<IAttachmentStorageService>(), NullLogger<ZzzAnnihilationApplicationService>.Instance);
        var context = Mock.Of<IApplicationContext>(c => c.GetParameter("server") == "Asia" && c.LToken == "test-token");

        var result = await service.ExecuteAsync(context);

        Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.AuthError));
        Assert.That(result.Error, Is.EqualTo(new CommandError(CommandErrorCode.AuthenticationRequired,
            CommandErrorTarget.AnnihilationSimulacrum)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ExecuteAsync_UsesServerCycleAndCachesTrialCard(bool missingStats)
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
            .ReturnsAsync(Available(fixture, 119));
        var profile = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        profile.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(new GameProfileDto { GameUid = "123" }));
        var images = new Mock<IImageUpdaterService>();
        images.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>())).ReturnsAsync(true);
        var renderer = new Mock<ICardService<ZzzAnnihilationData>>();
        renderer.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzAnnihilationData>>()))
            .ReturnsAsync(() => new MemoryStream([1]));
        var keys = new HashSet<string>();
        var storage = new Mock<IAttachmentStorageService>();
        storage.Setup(x => x.ExistsAsync(It.IsAny<string>()))
            .ReturnsAsync((string key, CancellationToken _) => keys.Contains(key));
        storage.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>()))
            .ReturnsAsync((string key, Stream _, CancellationToken _) => keys.Add(key));

        using var db = new TestDbContextFactory();
        await using var users = db.CreateDbContext<UserDbContext>();
        var service = new ZzzAnnihilationApplicationService(renderer.Object, images.Object, api.Object, profile.Object,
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
        renderer.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzAnnihilationData>>()), Times.Once);
        foreach (var name in new[] { "zzz/avatar_1091.png", "zzz/avatar_1011.png" })
            images.Verify(x => x.UpdateImageAsync(It.Is<IImageData>(i => i.Name == name),
                It.IsAny<IImageProcessor>()), Times.Once);
    }

    private static Result<GameApiResponse<ZzzAnnihilationData>> Available(JsonNode fixture, int refreshTime)
    {
        fixture["refresh_time"] = refreshTime;
        return Result<GameApiResponse<ZzzAnnihilationData>>.Success(
            GameApiResponse<ZzzAnnihilationData>.Available(fixture.Deserialize<ZzzAnnihilationData>()!));
    }
}
