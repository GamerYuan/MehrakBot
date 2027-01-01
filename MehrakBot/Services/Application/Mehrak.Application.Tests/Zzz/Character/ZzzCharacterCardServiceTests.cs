#region

using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz;
using Mehrak.Application.Zzz.Character;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Zzz.Character;

[Parallelizable(ParallelScope.Fixtures)]
public class ZzzCharacterCardServiceTests
{
    private static readonly ZzzMetadataProvider Metadata = new();
    private static string TestDataPath => Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz");

    private ZzzCharacterCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "1300000000";
    private const ulong TestUserId = 1;

    [SetUp]
    public async Task Setup()
    {
        m_Service = new ZzzCharacterCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("Jane_TestData.json", "Character_Jane_GoldenImage.jpg", "ZzzCharacter_Jane")]
    [TestCase("Miyabi_TestData.json", "Character_Miyabi_GoldenImage.jpg", "ZzzCharacter_Miyabi")]
    [TestCase("Yixuan_TestData.json", "Character_Yixuan_GoldenImage.jpg", "ZzzCharacter_Yixuan")]
    public async Task GenerateCharacterCardAsync_TestData_ShouldMatchGoldenImage(string testDataFileName,
        string goldenImageFileName, string testName)
    {
        var characterDetail =
            JsonSerializer.Deserialize<ZzzFullAvatarData>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, testDataFileName)));
        Assert.That(characterDetail, Is.Not.Null);

        var goldenImage = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets",
            goldenImageFileName));

        var profile = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<ZzzFullAvatarData>(TestUserId, characterDetail, profile);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);
        Assert.That(image, Is.Not.Null);

        MemoryStream memoryStream = new();
        await image.CopyToAsync(memoryStream);
        memoryStream.Position = 0;
        var generatedImageBytes = memoryStream.ToArray();

        // Save generated image to output folder for comparison
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory, $"{testName}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, generatedImageBytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory, $"{testName}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(generatedImageBytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream), "Generated image should match the golden image");
    }

    [Test]
    public async Task GenerateCharacterCardAsync_WhenUserHasActivePortrait_UsesUserPortraitImage()
    {
        // Arrange - provide a recognizable portrait image (solid red 800x1000 PNG) via the context.
        await using var portraitStream =
            PortraitServiceMockFactory.CreateSolidColorPngStream(800, 1000, (255, 0, 0));

        var cardService = new ZzzCharacterCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            CardBenchmarkMetrics.Create());
        await cardService.InitializeAsync();

        var characterDetail =
            JsonSerializer.Deserialize<ZzzFullAvatarData>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Jane_TestData.json")));
        Assert.That(characterDetail, Is.Not.Null);

        var profile = GetTestUserGameData();
        var cardContext = new BaseCardGenerationContext<ZzzFullAvatarData>(TestUserId, characterDetail, profile);
        cardContext.SetParameter("server", Server.Asia);
        cardContext.PortraitImageStream = portraitStream;

        // Act
        await using var image = await cardService.GetCardAsync(cardContext);

        // The custom stream must change the portrait, not merely produce a nonempty card.
        Assert.That(image, Is.Not.Null);
        Assert.That(image.Length, Is.GreaterThan(0));

        // Save the generated image to the Output folder for visual inspection.
        using MemoryStream generatedImage = new();
        await image.CopyToAsync(generatedImage);
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(outputDirectory, "ZzzCharacter_UserPortrait_Generated.jpg"),
            generatedImage.ToArray());

        cardContext.PortraitImageStream = null;
        await using var stockImage = await cardService.GetCardAsync(cardContext);
        using MemoryStream stockBuffer = new();
        await stockImage.CopyToAsync(stockBuffer);
        var comparison = PerceptualImageComparator.Compare(stockBuffer.ToArray(), generatedImage.ToArray(),
            PerceptualImageComparator.DefaultDctSimilarityPercent);
        Assert.Multiple(() =>
        {
            Assert.That(comparison.DimensionsMatch, Is.True);
            Assert.That(comparison.IsEquivalent, Is.False, "The supplied red portrait must differ from stock artwork.");
        });
    }

    [Test]
    public async Task GenerateCharacterCardAsync_WhenUserPortraitDownloadFails_FallsBackToStockPortrait()
    {
        // Arrange - no PortraitImageStream set, simulating a failed download. The card service
        // should fall back to the stock portrait path.
        var storage = S3TestHelper.Instance.ImageRepository;
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.ListFilesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string prefix, CancellationToken token) => storage.ListFilesAsync(prefix, token));
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken token) => storage.DownloadFileToStreamAsync(key, token));

        var cardService = new ZzzCharacterCardService(
            Metadata,
            repository.Object,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            CardBenchmarkMetrics.Create());
        await cardService.InitializeAsync();

        var characterDetail =
            JsonSerializer.Deserialize<ZzzFullAvatarData>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Jane_TestData.json")));
        Assert.That(characterDetail, Is.Not.Null);

        var goldenImage = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets", "Character_Jane_GoldenImage.jpg"));

        var profile = GetTestUserGameData();
        var cardContext = new BaseCardGenerationContext<ZzzFullAvatarData>(TestUserId, characterDetail, profile);
        cardContext.SetParameter("server", Server.Asia);

        // Act - should not throw; falls back to the stock portrait.
        var image = await cardService.GetCardAsync(cardContext);
        Assert.That(image, Is.Not.Null);

        // Jane's six slots share two suit images.
        var diskKeys = characterDetail.AvatarList[0].Equip.Select(disk => disk.ToImageName()).Distinct().ToArray();
        Assert.That(diskKeys, Has.Length.EqualTo(2));
        foreach (var key in diskKeys)
            repository.Verify(x => x.DownloadFileToStreamAsync(key, It.IsAny<CancellationToken>()), Times.Once);

        // Assert - the card should match the stock golden image (same test data + params),
        // proving the fallback path produces a byte-identical result rather than a degraded one.
        MemoryStream generatedImage = new();
        await image.CopyToAsync(generatedImage);
        generatedImage.Position = 0;
        var generatedImageBytes = generatedImage.ToArray();

        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        await File.WriteAllBytesAsync(
            Path.Combine(outputDirectory, "ZzzCharacter_DownloadFailFallback_Generated.jpg"),
            generatedImageBytes);
        await File.WriteAllBytesAsync(
            Path.Combine(outputDirectory, "ZzzCharacter_DownloadFailFallback_Golden.jpg"),
            goldenImage);

        Assert.That(generatedImageBytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(generatedImage, IsImage.IdenticalTo(goldenStream),
            "Generated fallback image should match the golden image");
    }

    [Test]
    public async Task GenerateCharacterCardAsync_WhenOutfitPortraitMissing_FallsBackToBasePortrait()
    {
        // Arrange - equip an outfit whose portrait is not in storage (no portrait_1261_8888.png
        // asset exists); the card service must fall back to the base portrait_1261.png.
        var cardService = new ZzzCharacterCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            CardBenchmarkMetrics.Create());
        await cardService.InitializeAsync();

        var characterDetail =
            JsonSerializer.Deserialize<ZzzFullAvatarData>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Jane_TestData.json")));
        Assert.That(characterDetail, Is.Not.Null);

        characterDetail.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";

        var profile = GetTestUserGameData();
        var cardContext = new BaseCardGenerationContext<ZzzFullAvatarData>(TestUserId, characterDetail, profile);
        cardContext.SetParameter("server", Server.Asia);

        // Act - must not throw (ImageNotFoundException from the missing outfit portrait is
        // caught and the base portrait is loaded instead).
        var image = await cardService.GetCardAsync(cardContext);

        Assert.That(image, Is.Not.Null);
        Assert.That(image.Length, Is.GreaterThan(0));
        using MemoryStream generatedImage = new();
        await image.CopyToAsync(generatedImage);
        generatedImage.Position = 0;
        await using var goldenStream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets", "Character_Jane_GoldenImage.jpg"));
        Assert.That(generatedImage, IsImage.IdenticalTo(goldenStream),
            "A missing outfit portrait must render the base portrait, not a blank or unrelated image.");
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
    [TestCase("Jane_TestData.json", "Character_Jane_GoldenImage.jpg")]
    [TestCase("Miyabi_TestData.json", "Character_Miyabi_GoldenImage.jpg")]
    [TestCase("Yixuan_TestData.json", "Character_Yixuan_GoldenImage.jpg")]
    public async Task GenerateGoldenImage(string testDataFileName, string
        goldenImageFileName)
    {
        var characterDetail =
            JsonSerializer.Deserialize<ZzzFullAvatarData>(await
            File.ReadAllTextAsync(Path.Combine(TestDataPath, testDataFileName)));
        Assert.That(characterDetail, Is.Not.Null);

        var profile = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<ZzzFullAvatarData>(TestUserId, characterDetail, profile);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        var fileStream = File.Create(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz", "TestAssets",
            goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();
        await fileStream.DisposeAsync();

        Assert.That(image, Is.Not.Null);
    }

}
