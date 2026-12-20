using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Zenkov;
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

namespace Mehrak.Application.Tests.Zzz.Zenkov;

[TestFixture]
public class ZzzZenkovApplicationServiceTests
{
    [Test]
    public async Task ExecuteAsync_PrimaryApiRejectsCookies_RequiresAuthentication()
    {
        var api = new Mock<IApiService<GameApiResponse<ZzzZenkovData>, BaseHoYoApiContext>>();
        api.Setup(x => x.GetAsync(It.IsAny<BaseHoYoApiContext>()))
            .ReturnsAsync(Result<GameApiResponse<ZzzZenkovData>>.Failure(StatusCode.Unauthorized));
        var profile = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        profile.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(new GameProfileDto { GameUid = "123" }));
        using var db = new TestDbContextFactory();
        await using var users = db.CreateDbContext<UserDbContext>();
        var service = new ZzzZenkovApplicationService(
            Mock.Of<ICardService<ZenkovCardData>>(), Mock.Of<IImageUpdaterService>(), api.Object,
            profile.Object, users, Mock.Of<IAttachmentStorageService>(), NullLogger<ZzzZenkovApplicationService>.Instance);
        var context = Mock.Of<IApplicationContext>(c => c.GetParameter("server") == "Asia" && c.LToken == "test-token");

        var result = await service.ExecuteAsync(context);

        Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.AuthError));
        Assert.That(result.Error, Is.EqualTo(new CommandError(CommandErrorCode.AuthenticationRequired,
            CommandErrorTarget.ZenkovAbstract)));
    }

    [Test]
    public async Task ExecuteAsync_CachesByDisplayedProgressAndLoadsOnlyUnlockedItemsInShowcaseOrder()
    {
        var api = new Mock<IApiService<GameApiResponse<ZzzZenkovData>, BaseHoYoApiContext>>();
        api.SetupSequence(x => x.GetAsync(It.Is<BaseHoYoApiContext>(c => c.Region == "prod_gf_jp" && c.GameUid == "123")))
            .ReturnsAsync(Available(365507, 2359906))
            .ReturnsAsync(Available(365506, 2359905))
            .ReturnsAsync(Available(359999, 2359904));
        var profile = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        profile.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(new GameProfileDto { GameUid = "123" }));
        var images = new Mock<IImageUpdaterService>();
        images.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>())).ReturnsAsync(true);
        var renders = new List<ICardGenerationContext<ZenkovCardData>>();
        var renderer = new Mock<ICardService<ZenkovCardData>>();
        renderer.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZenkovCardData>>()))
            .Callback<ICardGenerationContext<ZenkovCardData>, CancellationToken>((card, _) => renders.Add(card))
            .ReturnsAsync(() => new MemoryStream([1]));
        var keys = new HashSet<string>();
        var storage = new Mock<IAttachmentStorageService>();
        storage.Setup(x => x.ExistsAsync(It.IsAny<string>()))
            .ReturnsAsync((string key, CancellationToken _) => keys.Contains(key));
        storage.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>()))
            .ReturnsAsync((string key, Stream _, CancellationToken _) => keys.Add(key));

        using var db = new TestDbContextFactory();
        await using var users = db.CreateDbContext<UserDbContext>();
        var service = new ZzzZenkovApplicationService(renderer.Object, images.Object, api.Object, profile.Object,
            users, storage.Object, NullLogger<ZzzZenkovApplicationService>.Instance);
        var context = Mock.Of<IApplicationContext>(c => c.GetParameter("server") == "Asia" && c.LToken == "test-token");

        var first = await service.ExecuteAsync(context);
        var second = await service.ExecuteAsync(context);

        Assert.That(first.Outcome, Is.TypeOf<EndgameOutcome>());
        var outcome = (EndgameOutcome)first.Outcome!;
        Assert.That(outcome.Mode, Is.EqualTo(EndgameMode.ZenkovAbstract));
        Assert.That(outcome.Image, Is.EqualTo(StorageReference.Attachment(keys.Single())));
        Assert.That(second.Outcome, Is.EqualTo(outcome));
        Assert.That(renders, Has.Count.EqualTo(1));
        var data = renders.Single().Data;
        Assert.That(data.Season!.Coin!.Current, Is.EqualTo(21200));
        Assert.That(data.Goods!.Items.Select(item => item.Id), Is.EqualTo(new[] { 20, 13, 15 }));
        Assert.That(data.Medals!.Items, Has.Count.EqualTo(1));
        images.Verify(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()), Times.Exactly(4));
        images.Verify(x => x.UpdateImageAsync(It.Is<IImageData>(i => i.Url == "locked.png"),
            It.IsAny<IImageProcessor>()), Times.Never);

        var third = await service.ExecuteAsync(context);
        Assert.That(third.IsSuccess, Is.True);
        Assert.That(keys, Has.Count.EqualTo(2));
        Assert.That(renders.Last().Data.WeeklyHours, Is.LessThan(data.WeeklyHours));
    }

    [TestCase(0, true, "-")]
    [TestCase(881, true, "8.81%")]
    [TestCase(5000, true, "50.00%")]
    [TestCase(9999, true, "50%+")]
    [TestCase(42, false, "#42")]
    public void Rank_RespectsDisplayModeAndPercentageCutoff(int rank, bool isPercent, string expected)
    {
        var map = new ZenkovMap("Janus Illusion", true, true, 5714, "9.56M", rank, isPercent);
        Assert.That(ZzzZenkovCardService.Rank(map), Is.EqualTo(expected));
    }

    private static Result<GameApiResponse<ZzzZenkovData>> Available(int weekly, int season)
    {
        var data = JsonSerializer.Deserialize<ZzzZenkovData>($$$"""
            {
              "collect_total_value":"372.13M","big_red_num":"310","millions_evacuations":"80",
              "abyss_unlock":true,"abyss_duty":{"cur_duty":8000,"max_duty":8000},"refresh_time":{{{weekly}}},
              "season_data":{"cur_season_id":4,"season_level":6,"season_stage":5,"refresh_time":{{{season}}},
                "season_quest":{"cur_quest":4,"max_quest":5},"season_coin":{"cur_coin":21200,"max_coin":18000}},
              "map_list":[],
              "collection_data":{
                "medal_data":{"cur":1,"total":1,"list":[{"medal_id":1,"medal_icon":"badge.png","unlock":true}]},
                "goods_data":{"cur":3,"total":4,"list":[
                  {"goods_id":15,"goods_icon":"tv.png","number":15,"unlock":true},
                  {"goods_id":13,"goods_icon":"ballad.png","number":15,"unlock":true},
                  {"goods_id":12,"goods_icon":"locked.png","number":0,"unlock":false},
                  {"goods_id":20,"goods_icon":"trophy.png","number":33,"unlock":true}
                ]}
              }
            }
            """);
        return Result<GameApiResponse<ZzzZenkovData>>.Success(GameApiResponse<ZzzZenkovData>.Available(data!));
    }
}
