using Mehrak.Domain.Shared.Models;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Tests.Helpers;
using Mehrak.GameApi.Zzz;
using Microsoft.Extensions.Logging.Abstractions;

namespace Mehrak.GameApi.Tests.Zzz;

[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ZzzAnnihilationApiServiceTests
{
    private const string Available = """
        {
          "retcode": 0, "message": "OK", "data": {
            "start_time": {"year":2026,"month":10,"day":21,"hour":6},
            "end_time": {"year":2027,"month":1,"day":13,"hour":5,"minute":59,"second":59},
            "unlock": true,
            "list": [{
              "star":4, "rank":294,
              "challenge_time":{"year":0,"month":0,"day":0,"hour":0,"minute":1,"second":43},
              "boss":{"name":"Haytor","icon":"boss.png","medal":{"medal_id":17001,"medal_icon":"medal.png","is_no_injured":true}},
              "avatar_list":[{"id":1091,"level":0,"rarity":"S","role_square_url":"avatar.png"}]
            }]
          }
        }
        """;

    private readonly FakeHttpMessageHandler m_Handler = new();
    private readonly BaseHoYoApiContext m_Context = new(1, 100, "test-token", "900000001", "prod_gf_jp");

    private ZzzAnnihilationApiService CreateService() =>
        new(m_Handler.ToHttpClientFactory(), NullLogger<ZzzAnnihilationApiService>.Instance);

    [Test]
    public async Task GetAsync_UsesCurrentScheduleAndReadsChallengeAsDuration()
    {
        m_Handler.EnqueueJson(Available);
        var result = await CreateService().GetAsync(m_Context);

        Assert.That(result.IsSuccess, Is.True);
        var request = m_Handler.LastRequest!;
        var challenge = result.Data!.Payload!.List.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo(
                "https://sg-act-public-api.hoyolab.com/event/game_record_zzz/api/zzz/holo_boss_detail?region=prod_gf_jp&uid=900000001&schedule_type=1"));
            Assert.That(request.Headers.GetValues("Cookie").Single(), Is.EqualTo("ltoken_v2=test-token; ltuid_v2=100;"));
            Assert.That(challenge.GetDuration(), Is.EqualTo(TimeSpan.FromSeconds(103)));
            Assert.That(challenge.Boss.Medal!.IsNoInjured, Is.True);
            Assert.That(challenge.AvatarList.Single().Id, Is.EqualTo(1091));
            Assert.That(challenge.Star, Is.EqualTo(4));
            Assert.That(challenge.Rank, Is.EqualTo(294));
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
    public async Task GetAsync_NoRecords_ReturnsSuccessfulOutcome(string unlock, GameApiAvailability expected)
    {
        m_Handler.EnqueueJson($$$"""
            {"retcode":0,"message":"OK","data":{"start_time":{},"end_time":{},"unlock":{{{unlock}}},"list":[]}}
            """);
        var result = await CreateService().GetAsync(m_Context);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Data!.Availability, Is.EqualTo(expected));
        Assert.That(result.Data.Payload, Is.Null);
    }

    [TestCase("\"month\":10", "\"month\":13")]
    [TestCase("\"second\":43", "\"second\":60")]
    [TestCase("\"name\":\"Haytor\"", "\"name\":null")]
    [TestCase("\"rarity\":\"S\"", "\"rarity\":\"\"")]
    [TestCase("\"avatar_list\":[", "\"avatar_list\":[null,")]
    public async Task GetAsync_MalformedChallengeOrSchedule_ReturnsControlledFailure(string original, string invalid)
    {
        m_Handler.EnqueueJson(Available.Replace(original, invalid));
        var result = await CreateService().GetAsync(m_Context);

        Assert.That(result.StatusCode, Is.EqualTo(StatusCode.ExternalServerError));
    }
}
