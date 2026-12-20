using Mehrak.Application.Zzz;

namespace Mehrak.Application.Tests.Zzz;

[TestFixture]
public class ZzzRankFlairTests
{
    [TestCase(199, 1)]
    [TestCase(200, 2)]
    [TestCase(299, 2)]
    [TestCase(300, 3)]
    [TestCase(599, 3)]
    [TestCase(600, 4)]
    [TestCase(2099, 4)]
    [TestCase(2100, 5)]
    [TestCase(9999, 5)]
    public void ImageName_SelectsAssaultTierAtPercentileBoundaries(int hundredths, int tier)
    {
        Assert.That(ZzzRankFlair.ImageName(hundredths), Is.EqualTo($"zzz/rank_bg_{tier}.png"));
    }
}
