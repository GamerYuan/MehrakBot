using Mehrak.Domain.Shared.Models;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Tests.Helpers;
using Mehrak.GameApi.Zzz;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mehrak.GameApi.Tests.Zzz;

[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ZzzZenkovApiServiceTests
{
    private readonly FakeHttpMessageHandler m_Handler = new();
    private readonly BaseHoYoApiContext m_Context = new(1, 100, "test-token", "900000001", "prod_gf_jp");

    private ZzzZenkovApiService CreateService() =>
        new(m_Handler.ToHttpClientFactory(), NullLogger<ZzzZenkovApiService>.Instance);

    [Test]
    public async Task GetAsync_RequestsAbstractAndReadsMapAndCollectionWithoutSeason()
    {
        m_Handler.EnqueueJson("""
            {"retcode":0,"message":"OK","data":{
                "abyss_unlock":true,"season_unlock":false,"season_data":null,
                "map_list":[{"map_name":"Janus Illusion","hell_unlock":true,"is_challenge":true,
                    "leave_percent":5714,"max_price":"9.56M","max_rank":9999,"is_show_percent":true}],
                "collection_data":{"goods_data":{"cur":1,"total":2,"list":[
                    {"goods_id":4360015,"goods_icon":"tv.png","number":29,"unlock":true},
                    {"goods_id":4360017,"goods_icon":"locked.png","number":0,"unlock":false}
                ]}}
            }}
            """);
        var result = await CreateService().GetAsync(m_Context);

        Assert.That(result.IsSuccess, Is.True);
        var request = m_Handler.LastRequest!;
        var data = result.Data!.Payload!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(
                "https://sg-act-public-api.hoyolab.com/event/game_record_zzz/api/zzz/zenkov_abstract_info?region=prod_gf_jp&uid=900000001"));
            Assert.That(request.Headers.GetValues("Cookie").Single(), Is.EqualTo("ltoken_v2=test-token; ltuid_v2=100;"));
            Assert.That(data.Maps.Single().EvacuationRate, Is.EqualTo(5714));
            Assert.That(data.Collection!.Goods!.Items[0].Number, Is.EqualTo(29));
            Assert.That(data.Collection.Goods.Items[1].Unlocked, Is.False);
        }
    }

    [TestCase(-100)]
    [TestCase(10001)]
    public async Task GetAsync_InvalidCookies_ReturnsUnauthorized(int retcode)
    {
        m_Handler.EnqueueJson($$"""{"retcode":{{retcode}},"message":"Not logged in","data":null}""");
        var result = await CreateService().GetAsync(m_Context);

        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.Unauthorized));
        Assert.That(result.ErrorMessage, Is.EqualTo("Invalid HoYoLAB UID or Cookies. Please authenticate again."));
    }

    [TestCase("true", GameApiAvailability.Empty)]
    [TestCase("false", GameApiAvailability.Locked)]
    public async Task GetAsync_NoRecords_DistinguishesEmptyFromLocked(string unlocked, GameApiAvailability expected)
    {
        m_Handler.EnqueueJson($$$$"""
            {"retcode":0,"message":"OK","data":{"abyss_unlock":{{{{unlocked}}}},"season_unlock":false,
                "collect_total_value":"","big_red_num":"","millions_evacuations":"","refresh_time":60877,
                "abyss_duty":null,"season_data":null,"map_list":[],"collection_data":null,
                "mining_data":{"unlock":false,"pipeline_list":[]}}}
            """);
        var result = await CreateService().GetAsync(m_Context);
        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Data!.Availability, Is.EqualTo(expected));
        Assert.That(result.Data.Payload, Is.Null);
    }

    [TestCase("null")]
    [TestCase("""{"unlock":true,"goods_id":1,"goods_icon":null}""")]
    public async Task GetAsync_InvalidShowcase_ReturnsControlledFailure(string item)
    {
        m_Handler.EnqueueJson($$$$"""
            {"retcode":0,"message":"OK","data":{"abyss_unlock":true,"map_list":[],
              "collection_data":{"goods_data":{"cur":1,"total":1,"list":[{{{{item}}}}]}}
            }}
            """);
        var result = await CreateService().GetAsync(m_Context);
        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.ExternalServerError));
    }
}
