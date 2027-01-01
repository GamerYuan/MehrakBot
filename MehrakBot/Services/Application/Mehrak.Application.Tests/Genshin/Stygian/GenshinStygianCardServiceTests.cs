#region

using System.Security.Cryptography;
using System.Text.Json;
using Mehrak.Application.Genshin.Stygian;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Genshin.Types;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Genshin.Stygian;

[Parallelizable(ParallelScope.Fixtures)]
public class GenshinStygianCardServiceTests
{
    private GenshinStygianCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;

    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData");

    [SetUp]
    public async Task Setup()
    {
        m_Service = new GenshinStygianCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<GenshinStygianCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("Stygian_TestData_1.json")]
    [TestCase("Stygian_TestData_2.json")]
    [TestCase("Stygian_TestData_3.json")]
    public async Task GetTheaterCardAsync_AllTestData_MatchesGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<StygianData>(
                File.OpenRead(Path.Combine(TestDataPath, "Genshin", testDataFileName)));
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Genshin",
                "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<StygianData>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var stream = await m_Service.GetCardAsync(cardContext);
        MemoryStream memoryStream = new();
        await stream.CopyToAsync(memoryStream);
        memoryStream.Position = 0;

        var bytes = memoryStream.ToArray();

        // Save generated image to output folder for comparison
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"GenshinStygian_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"GenshinStygian_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream));
    }

    [Test]
    public async Task GetCardAsync_BossArtworkChangedUnderSameKey_UsesCurrentBytes()
    {
        var data = JsonSerializer.Deserialize<StygianData>(
            await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Genshin", "Stygian_TestData_1.json")))!;
        var context = new BaseCardGenerationContext<StygianData>(TestUserId, data, GetTestUserGameData());
        context.SetParameter("server", Server.Asia);
        var bosses = data.Single.Challenge!.Select(x => x.Monster.ToImageName()).ToArray();
        var images = S3TestHelper.Instance.ImageRepository;
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        var replacement = bosses[0];
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken token) =>
                images.DownloadFileToStreamAsync(name == bosses[0] ? replacement : name, token));
        var service = new GenshinStygianCardService(repository.Object,
            Mock.Of<ILogger<GenshinStygianCardService>>(), CardBenchmarkMetrics.Create());
        await service.InitializeAsync();

        async Task<byte[]> RenderAsync()
        {
            await using var stream = await service.GetCardAsync(context);
            return await SHA256.HashDataAsync(stream);
        }

        var original = await RenderAsync();
        var concurrent = await Task.WhenAll(RenderAsync(), RenderAsync());
        foreach (var digest in concurrent)
            Assert.That(digest, Is.EqualTo(original));

        replacement = bosses[1];
        Assert.That(await RenderAsync(), Is.Not.EqualTo(original));
        replacement = bosses[0];
        Assert.That(await RenderAsync(), Is.EqualTo(original));
        repository.Verify(x => x.DownloadFileToStreamAsync(bosses[0], It.IsAny<CancellationToken>()), Times.Exactly(5));

        repository.Setup(x => x.DownloadFileToStreamAsync(bosses[0], It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ImageNotFoundException(bosses[0]));
        var error = await Assert.ThrowsAsync<ImageNotFoundException>(() => RenderAsync());
        Assert.That(error.FileName, Is.EqualTo(bosses[0]));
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

    [Explicit]
    [Test]
    [TestCase("Stygian_TestData_1.json")]
    [TestCase("Stygian_TestData_2.json")]
    [TestCase("Stygian_TestData_3.json")]
    public async Task GenerateGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<StygianData>(
                File.OpenRead(Path.Combine(TestDataPath, "Genshin", testDataFileName)));
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<StygianData>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        await using var stream = await m_Service.GetCardAsync(cardContext);

        using var fileStream = File.Create(Path.Combine(AppContext.BaseDirectory, "Assets", "Genshin",
            "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        await stream.CopyToAsync(fileStream);
        await fileStream.FlushAsync();
    }
}
