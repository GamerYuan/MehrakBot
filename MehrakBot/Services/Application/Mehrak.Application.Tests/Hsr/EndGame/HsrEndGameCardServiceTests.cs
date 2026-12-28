#region

using System.Text.Json;
using System.Text.Json.Serialization;
using Mehrak.Application.Hsr;
using Mehrak.Application.Hsr.EndGame;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Domain.Card;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Hsr.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Hsr.EndGame;

[Parallelizable(ParallelScope.Fixtures)]
public class HsrPureFictionCardServiceTests
{
    private HsrPureFictionCardService m_Service = null!;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData");

    [OneTimeSetUp]
    public async Task Setup()
    {
        m_Service = new HsrPureFictionCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<HsrPureFictionCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [OneTimeTearDown]
    public void TearDown() => m_Service?.Dispose();

    [Test]
    public async Task ApplicationStartup_EndGameRenderersSurviveInitializationScope()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IImageRepository>(S3TestHelper.Instance.ImageRepository);
        services.AddSingleton<IApplicationMetrics>(CardBenchmarkMetrics.Create());
        services.AddHsrApplicationServices();
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var initializer = new AsyncInitializationHostedService(provider,
            Mock.Of<ILogger<AsyncInitializationHostedService>>());
        await initializer.StartAsync(CancellationToken.None);

        foreach (var (mode, file) in new[]
        {
            (HsrEndGameMode.PureFiction, "Pf_TestData_1.json"),
            (HsrEndGameMode.ApocalypticShadow, "As_TestData_1.json")
        })
        {
            var renderer = provider.GetRequiredKeyedService<ICardService<HsrEndInformation>>(mode);
            var json = await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Hsr", file));
            var data = JsonSerializer.Deserialize<HsrEndInformation>(json, JsonOptions)!;
            var context = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, data, GetTestUserGameData());
            context.SetParameter("server", Server.Asia);
            using var card = await renderer.GetCardAsync(context);
            Assert.That(card.Length, Is.GreaterThan(0));
        }

        var memory = provider.GetRequiredService<ICardService<HsrMemoryInformation>>();
        var memoryJson = await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Hsr", "Moc_TestData_1.json"));
        var memoryData = JsonSerializer.Deserialize<HsrMemoryInformation>(memoryJson, JsonOptions)!;
        var memoryContext = new BaseCardGenerationContext<HsrMemoryInformation>(TestUserId, memoryData, GetTestUserGameData());
        memoryContext.SetParameter("server", Server.Asia);
        using var memoryCard = await memory.GetCardAsync(memoryContext);
        Assert.That(memoryCard.Length, Is.GreaterThan(0));
    }

    [Test]
    public async Task GetCardAsync_ConcurrentProfilesUseIndependentBackgrounds()
    {
        var json = await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Hsr", "Pf_TestData_1.json"));
        async Task<byte[]> RenderAsync(string nickname)
        {
            var data = JsonSerializer.Deserialize<HsrEndInformation>(json, JsonOptions)!;
            var profile = new GameProfileDto { GameUid = TestUid, Nickname = nickname, Level = 70 };
            var context = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, data, profile);
            context.SetParameter("server", Server.Asia);

            await using var card = await m_Service.GetCardAsync(context);
            return await System.Security.Cryptography.SHA256.HashDataAsync(card);
        }

        var first = await RenderAsync("First");
        var second = await RenderAsync("Second");
        Assert.That(first, Is.Not.EqualTo(second));

        var cards = await Task.WhenAll(RenderAsync("Second"), RenderAsync("First"), RenderAsync("Second"));
        Assert.That(cards[0], Is.EqualTo(second));
        Assert.That(cards[1], Is.EqualTo(first));
        Assert.That(cards[2], Is.EqualTo(second));
    }

    [Test]
    [TestCase("Pf_TestData_1.json")]
    [TestCase("Pf_TestData_2.json")]
    [TestCase("Pf_TestData_3.json")]
    [TestCase("Pf_TestData_4.json")]
    [TestCase("Pf_TestData_5.json")]
    [TestCase("Pf_TestData_6.json")]
    public async Task GetCardAsync_PureFictionTestData_MatchesGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<HsrEndInformation>(
                File.OpenRead(Path.Combine(TestDataPath, "Hsr", testDataFileName)), JsonOptions);
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
                "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var stream = await m_Service.GetCardAsync(cardContext);
        MemoryStream memoryStream = new();
        await stream.CopyToAsync(memoryStream);
        memoryStream.Position = 0;

        var bytes = memoryStream.ToArray();

        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"HsrPf_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"HsrPf_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream));
    }

    [Explicit]
    [Test]
    [TestCase("Pf_TestData_1.json", "Pf_GoldenImage_1.jpg")]
    [TestCase("Pf_TestData_2.json", "Pf_GoldenImage_2.jpg")]
    [TestCase("Pf_TestData_3.json", "Pf_GoldenImage_3.jpg")]
    [TestCase("Pf_TestData_4.json", "Pf_GoldenImage_4.jpg")]
    [TestCase("Pf_TestData_5.json", "Pf_GoldenImage_5.jpg")]
    [TestCase("Pf_TestData_6.json", "Pf_GoldenImage_6.jpg")]
    public async Task GeneratePureFictionGoldenImage(string testDataFileName, string goldenImageFileName)
    {
        var testData = await JsonSerializer.DeserializeAsync<HsrEndInformation>(
               File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr", testDataFileName)), JsonOptions);
        Assert.That(testData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        await using var fileStream = File.Create(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
            "TestAssets", goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();

        Assert.That(image, Is.Not.Null);
    }

    private static GameProfileDto GetTestUserGameData()
    {
        return new GameProfileDto
        {
            GameUid = TestUid,
            Nickname = TestNickName,
            Level = 70
        };
    }
}

[Parallelizable(ParallelScope.Fixtures)]
public class HsrApocalypticShadowCardServiceTests
{
    private HsrApocalypticShadowCardService m_Service = null!;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;

    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    [OneTimeSetUp]
    public async Task Setup()
    {
        m_Service = new HsrApocalypticShadowCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<HsrApocalypticShadowCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [OneTimeTearDown]
    public void TearDown() => m_Service?.Dispose();

    [Test]
    [TestCase("As_TestData_1.json")]
    [TestCase("As_TestData_2.json")]
    [TestCase("As_TestData_3.json")]
    [TestCase("As_TestData_4.json")]
    [TestCase("As_TestData_5.json")]
    [TestCase("As_TestData_6.json")]
    public async Task GetCardAsync_ApocalypticShadowTestData_MatchesGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<HsrEndInformation>(
                File.OpenRead(Path.Combine(TestDataPath, "Hsr", testDataFileName)), JsonOptions);
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
                "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var stream = await m_Service.GetCardAsync(cardContext);
        MemoryStream memoryStream = new();
        await stream.CopyToAsync(memoryStream);
        memoryStream.Position = 0;

        var bytes = memoryStream.ToArray();

        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"HsrAs_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"HsrAs_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStreamAs = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStreamAs));
    }

    [Explicit]
    [Test]
    [TestCase("As_TestData_1.json", "As_GoldenImage_1.jpg")]
    [TestCase("As_TestData_2.json", "As_GoldenImage_2.jpg")]
    [TestCase("As_TestData_3.json", "As_GoldenImage_3.jpg")]
    [TestCase("As_TestData_4.json", "As_GoldenImage_4.jpg")]
    [TestCase("As_TestData_5.json", "As_GoldenImage_5.jpg")]
    [TestCase("As_TestData_6.json", "As_GoldenImage_6.jpg")]
    public async Task GenerateApocalypticShadowGoldenImage(string testDataFileName, string goldenImageFileName)
    {
        var testData = await JsonSerializer.DeserializeAsync<HsrEndInformation>(
            File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr", testDataFileName)), JsonOptions);
        Assert.That(testData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrEndInformation>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        await using var fileStream = File.Create(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
            "TestAssets", goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();

        Assert.That(image, Is.Not.Null);
    }

    private static GameProfileDto GetTestUserGameData()
    {
        return new GameProfileDto
        {
            GameUid = TestUid,
            Nickname = TestNickName,
            Level = 70
        };
    }
}
