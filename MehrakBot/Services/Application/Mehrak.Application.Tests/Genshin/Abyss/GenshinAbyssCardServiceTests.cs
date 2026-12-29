#region

using System.Text.Json;
using Mehrak.Application.Genshin.Abyss;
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

namespace Mehrak.Application.Tests.Genshin.Abyss;

[Parallelizable(ParallelScope.Fixtures)]
public class GenshinAbyssCardServiceTests
{
    private GenshinAbyssCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";

    private const ulong TestUserId = 1;

    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData");

    [SetUp]
    public async Task Setup()
    {
        m_Service = new GenshinAbyssCardService(S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<GenshinAbyssCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("Abyss_TestData_1.json")]
    [TestCase("Abyss_TestData_2.json")]
    [TestCase("Abyss_TestData_3.json")]
    public async Task GetAbyssCardAsync_AllTestData_MatchesGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<GenshinAbyssInformation>(
                File.OpenRead(Path.Combine(TestDataPath, "Genshin", testDataFileName)));
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Genshin",
                "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var cardContext = CreateContext(testData);

        var stream =
            await m_Service.GetCardAsync(cardContext);
        MemoryStream memoryStream = new();
        await stream.CopyToAsync(memoryStream);
        memoryStream.Position = 0;

        var bytes = memoryStream.ToArray();

        // Save generated image to output folder for comparison
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"GenshinAbyss_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"GenshinAbyss_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream));
    }

    [Test]
    public async Task GetCardAsync_RevealRankOverlapsFloor_LoadsEachPortraitOnce()
    {
        var data = await LoadAbyssDataAsync();
        var source = S3TestHelper.Instance.ImageRepository;
        var shared = data.RevealRank![0];
        var revealOnly = data.RevealRank[1];
        var battles = data.Floors!.Single(x => x.Index == 12).Levels!.SelectMany(x => x.Battles).ToList();
        Assert.That(battles.SelectMany(x => x.Avatars).Any(x => x.Id == shared.AvatarId), Is.True);
        foreach (var battle in battles)
            battle.Avatars.RemoveAll(x => x.Id == revealOnly.AvatarId);

        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken token) =>
                source.DownloadFileToStreamAsync(name, token));
        var service = new GenshinAbyssCardService(repository.Object,
            Mock.Of<ILogger<GenshinAbyssCardService>>(), CardBenchmarkMetrics.Create());
        await service.InitializeAsync();

        await using var card = await service.GetCardAsync(CreateContext(data));

        repository.Verify(x => x.DownloadFileToStreamAsync(shared.ToAvatarImageName(), It.IsAny<CancellationToken>()), Times.Once);
        repository.Verify(x => x.DownloadFileToStreamAsync(revealOnly.ToAvatarImageName(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Test]
    public async Task GetCardAsync_QueuedArtworkFailures_RetryEachRequestIndependently()
    {
        var context = CreateContext(await LoadAbyssDataAsync());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string name, CancellationToken token) =>
            {
                await release.Task.WaitAsync(token);
                throw new ImageNotFoundException(name);
            });
        var service = new GenshinAbyssCardService(repository.Object,
            Mock.Of<ILogger<GenshinAbyssCardService>>(), CardBenchmarkMetrics.Create());

        var renders = Enumerable.Range(0, 4).Select(_ => service.GetCardAsync(context)).ToArray();
        var activeReads = repository.Invocations.Count;
        release.SetResult();
        foreach (var render in renders)
            await Assert.ThrowsAsync<ImageNotFoundException>(() => render.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.That(activeReads, Is.EqualTo(16));
        var readsByKey = repository.Invocations.GroupBy(call => (string)call.Arguments[0]!);
        foreach (var reads in readsByKey)
            Assert.That(reads.Count(), Is.EqualTo(renders.Length), reads.Key);
    }

    [TestCase("floor")]
    [TestCase("side")]
    [TestCase("reveal")]
    public async Task GetCardAsync_PortraitFails_DrainsAllLoadsAndReportsFloorPortraitError(string blockedLoad)
    {
        var avatar = new AbyssAvatar { Id = 10000106, Icon = "" };
        var rank = new AbyssRankAvatar { AvatarId = avatar.Id, AvatarIcon = "" };
        var revealOnly = new AbyssRankAvatar { AvatarId = 10000107, AvatarIcon = "" };
        var battle = new Battle { Avatars = [avatar] };
        var data = new GenshinAbyssInformation
        {
            Floors = [new Floor { Index = 12, Levels = [new Level { Battles = [battle] }] }],
            DamageRank = [rank],
            DefeatRank = [rank],
            TakeDamageRank = [rank],
            EnergySkillRank = [rank],
            NormalSkillRank = [rank],
            RevealRank = [rank, revealOnly]
        };
        var portrait = avatar.ToImageName();
        var side = rank.ToImageName();
        var reveal = revealOnly.ToAvatarImageName();
        var blocked = blockedLoad switch
        {
            "floor" => portrait,
            "side" => side,
            "reveal" => reveal,
            _ => throw new ArgumentOutOfRangeException(nameof(blockedLoad))
        };
        var pending = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string name, CancellationToken _) => name == blocked
                ? pending.Task
                : Task.FromException<Stream>(new ImageNotFoundException(name)));
        var service = new GenshinAbyssCardService(repository.Object,
            Mock.Of<ILogger<GenshinAbyssCardService>>(), CardBenchmarkMetrics.Create());

        var generation = service.GetCardAsync(CreateContext(data));
        try
        {
            repository.Verify(x => x.DownloadFileToStreamAsync(portrait, It.IsAny<CancellationToken>()), Times.Once);
            repository.Verify(x => x.DownloadFileToStreamAsync(reveal, It.IsAny<CancellationToken>()), Times.Once);
            repository.Verify(x => x.DownloadFileToStreamAsync(side, It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(generation.IsCompleted, Is.False);
        }
        finally
        {
            pending.SetException(new ImageNotFoundException(blocked));
        }

        var error = await Assert.ThrowsAsync<ImageNotFoundException>(() => generation);
        Assert.That(error.FileName, Is.EqualTo(portrait));
    }

    private static async Task<GenshinAbyssInformation> LoadAbyssDataAsync()
    {
        await using var stream = File.OpenRead(Path.Combine(TestDataPath, "Genshin", "Abyss_TestData_1.json"));
        return (await JsonSerializer.DeserializeAsync<GenshinAbyssInformation>(stream))!;
    }

    private static BaseCardGenerationContext<GenshinAbyssInformation> CreateContext(GenshinAbyssInformation data)
    {
        var context = new BaseCardGenerationContext<GenshinAbyssInformation>(TestUserId, data, GetTestUserGameData());
        context.SetParameter("floor", 12);
        context.SetParameter("server", Server.Asia);
        context.SetParameter("constMap", GetConstMap());
        return context;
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

    private static Dictionary<int, int> GetConstMap()
    {
        return new Dictionary<int, int>
        {
            { 10000032, 6 },
            { 10000037, 1 },
            { 10000063, 2 },
            { 10000089, 6 },
            { 10000103, 3 },
            { 10000106, 0 },
            { 10000107, 4 },
            { 10000112, 5 }
        };
    }

    [Explicit]
    [Test]
    [TestCase("Abyss_TestData_1.json")]
    [TestCase("Abyss_TestData_2.json")]
    [TestCase("Abyss_TestData_3.json")]
    public async Task GenerateGoldenImage(string testDataFileName)
    {
        GenshinAbyssInformation? testData =
            await JsonSerializer.DeserializeAsync<GenshinAbyssInformation>(
                File.OpenRead(Path.Combine(TestDataPath, "Genshin", testDataFileName)));
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var cardContext = CreateContext(testData);

        await using var stream = await m_Service.GetCardAsync(cardContext);

        using var fileStream = File.Create(Path.Combine(AppContext.BaseDirectory, "Assets", "Genshin",
            "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        await stream.CopyToAsync(fileStream);
        await fileStream.FlushAsync();
    }

}
