using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Tower;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging;
using Moq;

namespace Mehrak.Application.Tests.Zzz.Tower;

[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ZzzTowerCardServiceTests
{
    private static string TestDataPath => Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz");

    private readonly Mock<IImageRepository> m_Repository = new(MockBehavior.Strict);
    private ZzzTowerCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "1300000000";
    private const ulong TestUserId = 1;

    [SetUp]
    public async Task Setup()
    {
        var repository = S3TestHelper.Instance.ImageRepository;
        m_Repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken token) => repository.DownloadFileToStreamAsync(name, token));

        m_Service = new ZzzTowerCardService(
            m_Repository.Object,
            Mock.Of<ILogger<ZzzTowerCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("Tower_TestData_1.json")]
    [TestCase("Tower_TestData_2.json")]
    [TestCase("Tower_TestData_3.json")]
    public async Task GetTowerCardAsync_TestData_ShouldMatchGoldenImage(string testData)
    {
        var towerData =
            JsonSerializer.Deserialize<ZzzTowerData>(await
                File.ReadAllTextAsync(Path.Combine(TestDataPath, testData)));
        Assert.That(towerData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        Dictionary<int, (int, int)> charMap = new()
        {
            { 1091, (60, 6) },
            { 1011, (60, 0) }
        };

        var context = new BaseCardGenerationContext<ZzzTowerData>(TestUserId, towerData, userGameData);
        context.SetParameter("server", Server.Asia);
        context.SetParameter("charMap", charMap);

        m_Repository.Invocations.Clear();
        var image = await m_Service.GetCardAsync(context);

        foreach (var name in towerData.DisplayAvatarRankList.Select(x => x.ToImageName()).Distinct())
            m_Repository.Verify(x => x.DownloadFileToStreamAsync(name, It.IsAny<CancellationToken>()), Times.Once);

        using var goldenImage = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets", $"{Path.GetFileNameWithoutExtension(testData).Replace("TestData", "GoldenImage")}.jpg"));

        Assert.That(image, Is.Not.Null);

        // Save generated image to output folder for comparison
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"ZzzTower_Data{Path.GetFileNameWithoutExtension(testData).Last()}_Generated.jpg");

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"ZzzTower_Data{Path.GetFileNameWithoutExtension(testData).Last()}_Golden.jpg");
        await using (var outputFileStream = File.OpenWrite(outputImagePath))
        {
            await image.CopyToAsync(outputFileStream);
        }

        await using (var outputFileStream = File.OpenWrite(outputGoldenImagePath))
        {
            await goldenImage.CopyToAsync(outputFileStream);
        }

        goldenImage.Position = 0;
        image.Position = 0;

        using MemoryStream goldenMs = new();
        await goldenImage.CopyToAsync(goldenMs);
        using MemoryStream imageMs = new();
        await image.CopyToAsync(imageMs);

        Assert.That(imageMs, IsImage.IdenticalTo(goldenMs), "Generated image should match the golden image");
    }

    [Explicit]
    [Test]
    [TestCase("Tower_TestData_1.json", "Tower_GoldenImage_1.jpg")]
    [TestCase("Tower_TestData_2.json", "Tower_GoldenImage_2.jpg")]
    [TestCase("Tower_TestData_3.json", "Tower_GoldenImage_3.jpg")]
    public async Task GenerateGoldenImage(string testDataFileName, string goldenImageFileName)
    {
        var towerData =
            JsonSerializer.Deserialize<ZzzTowerData>(await
                File.ReadAllTextAsync(Path.Combine(TestDataPath, testDataFileName)));
        Assert.That(towerData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        Dictionary<int, (int, int)> charMap = new()
        {
            { 1091, (60, 6) },
            { 1011, (60, 0) }
        };

        var context = new BaseCardGenerationContext<ZzzTowerData>(TestUserId, towerData, userGameData);
        context.SetParameter("server", Server.Asia);
        context.SetParameter("charMap", charMap);

        var image = await m_Service.GetCardAsync(context);

        var fileStream = File.Create(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz", "TestAssets", goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();
        await fileStream.DisposeAsync();

        Assert.That(image, Is.Not.Null);
    }

    private static GameProfileDto GetTestUserGameData()
    {
        return new GameProfileDto
        {
            GameUid = TestUid,
            Nickname = TestNickName,
            Level = 60
        };
    }
}
