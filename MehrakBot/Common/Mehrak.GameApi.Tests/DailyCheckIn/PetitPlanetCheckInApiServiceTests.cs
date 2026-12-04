using Mehrak.Domain.Shared.Enums;
using Mehrak.GameApi.DailyCheckIn;
using Mehrak.GameApi.GameRecord;
using Mehrak.GameApi.Tests.Helpers;
using Microsoft.Extensions.Logging;
using Moq;

namespace Mehrak.GameApi.Tests.DailyCheckIn;

[TestFixture]
public class PetitPlanetCheckInApiServiceTests
{
    private const string PetitPlanetSignUri =
        "https://sg-act-public-api.hoyolab.com/event/luna/hyg/os/sign";

    [Test]
    public async Task PetitPlanet_SendsExactSignRequest()
    {
        var handler = new FakeHttpMessageHandler();
        string? cookie = null;
        string? signGame = null;
        string? body = null;
        handler.Enqueue(request =>
        {
            cookie = request.Headers.GetValues("Cookie").Single();
            signGame = request.Headers.GetValues("X-Rpc-Signgame").Single();
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"retcode":0,"message":"OK","data":null}""");
        });

        var service = new DailyCheckInApiService(handler.ToHttpClientFactory(),
            new Mock<ILogger<DailyCheckInApiService>>().Object);
        var result = await service.GetAsync(
            new CheckInApiContext(1, 100, "synthetic-token", Game.PetitPlanet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data, Is.EqualTo(CheckInStatus.Success));
            Assert.That(handler.RequestCount, Is.EqualTo(1));
            Assert.That(handler.LastRequest!.Method, Is.EqualTo(HttpMethod.Post));
            Assert.That(handler.LastRequest.RequestUri!.ToString(), Is.EqualTo(PetitPlanetSignUri));
            Assert.That(cookie, Is.EqualTo("ltuid_v2=100; ltoken_v2=synthetic-token"));
            Assert.That(signGame, Is.EqualTo("hyg"));
            Assert.That(body, Is.EqualTo("""{"act_id":"e202611201450041"}"""));
            Assert.That(handler.LastRequest.Headers.Contains("X-Rpc-Language"), Is.False);
        }
    }

    [Test]
    public async Task PetitPlanet_ExactGameRecordName_MapsToPetitPlanet()
    {
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson("""
            {"retcode":0,"message":"OK","data":{"list":[
              {"has_role":true,"game_id":7,"game_role_id":"700000001","nickname":"Player",
               "region":"prod_gf_jp","level":42,"data":[],"region_name":"Asia",
               "game_name":"Petit Planet"}
            ]}}
            """);

        var service = new GameRecordApiService(handler.ToHttpClientFactory(),
            new Mock<ILogger<GameRecordApiService>>().Object);
        var result = await service.GetAsync(new GameRecordApiContext(1, 100, "synthetic-token"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Data!.Single().Game, Is.EqualTo(Game.PetitPlanet));
            Assert.That(result.Data!.Single().GameId, Is.EqualTo(7));
        }
    }

    [Test]
    public async Task ZenlessZoneZero_RetainsExistingSigngameHeader()
    {
        var handler = new FakeHttpMessageHandler();
        string? signGame = null;
        string? body = null;
        handler.Enqueue(request =>
        {
            signGame = request.Headers.GetValues("X-Rpc-Signgame").Single();
            body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return JsonResponse("""{"retcode":0,"message":"OK","data":null}""");
        });

        var service = new DailyCheckInApiService(handler.ToHttpClientFactory(),
            new Mock<ILogger<DailyCheckInApiService>>().Object);
        var result = await service.GetAsync(
            new CheckInApiContext(1, 100, "synthetic-token", Game.ZenlessZoneZero));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(handler.LastRequest!.RequestUri!.ToString(),
                Is.EqualTo("https://sg-public-api.hoyolab.com/event/luna/zzz/os/sign"));
            Assert.That(signGame, Is.EqualTo("zzz"));
            Assert.That(body, Is.EqualTo("""{"act_id":"e202406031448091"}"""));
        }
    }

    private static HttpResponseMessage JsonResponse(string json)
    {
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
        };
    }
}
