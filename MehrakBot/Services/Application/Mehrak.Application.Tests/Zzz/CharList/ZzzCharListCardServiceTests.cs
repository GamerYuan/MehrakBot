#region

using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz;
using Mehrak.Application.Zzz.CharList;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Zzz.CharList;

[Parallelizable(ParallelScope.Fixtures)]
public class ZzzCharListCardServiceTests
{
    private static readonly ZzzMetadataProvider Metadata = new();
    private static string TestDataPath => Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz");

    private ZzzCharListCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "1300000000";
    private const ulong TestUserId = 1;

    [SetUp]
    public async Task Setup()
    {
        m_Service = new ZzzCharListCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharListCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("CharList_TestData_1.json", "BangbooList_TestData_1.json", "CharList_GoldenImage_1.jpg", "CharList_1")]
    [TestCase("CharList_TestData_2.json", "BangbooList_TestData_2.json", "CharList_GoldenImage_2.jpg", "CharList_2")]
    [TestCase("CharList_TestData_3.json", "BangbooList_TestData_3.json", "CharList_GoldenImage_3.jpg", "CharList_3")]
    public async Task GenerateCharacterCardAsync_TestData_ShouldMatchGoldenImage(string charTestDataFile, string bangbooTestDataFile,
        string goldenImageFileName, string testName)
    {
        var characterDetail =
            JsonSerializer.Deserialize<ZzzBasicAvatarResponse>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, charTestDataFile)));
        var bangbooDetail =
            JsonSerializer.Deserialize<ZzzBuddyResponse>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, bangbooTestDataFile)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(characterDetail, Is.Not.Null);
            Assert.That(bangbooDetail, Is.Not.Null);
        }

        var goldenImage = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz",
            "TestAssets", goldenImageFileName));

        var profile = GetTestUserGameData();

        var cardContext = new
            BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
                TestUserId, (characterDetail.AvatarList, bangbooDetail.List), profile);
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
        var outputImagePath = Path.Combine(outputDirectory, $"ZZZ_{testName}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, generatedImageBytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory, $"ZZZ_{testName}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(generatedImageBytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream), "Generated image should match the golden image");
    }

    [Test]
    public async Task GetCardAsync_SinglePassRoster_MatchesMaterializedRoster()
    {
        var characters = JsonSerializer.Deserialize<ZzzBasicAvatarResponse>(
            await File.ReadAllTextAsync(Path.Combine(TestDataPath, "CharList_TestData_1.json")))!.AvatarList;
        var buddies = JsonSerializer.Deserialize<ZzzBuddyResponse>(
            await File.ReadAllTextAsync(Path.Combine(TestDataPath, "BangbooList_TestData_1.json")))!.List;

        async Task<byte[]> RenderAsync(IEnumerable<ZzzBasicAvatarData> avatars, IEnumerable<ZzzBuddyData> bangboo)
        {
            var context = new BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
                TestUserId, (avatars, bangboo), GetTestUserGameData());
            await using var card = await m_Service.GetCardAsync(context);
            return await System.Security.Cryptography.SHA256.HashDataAsync(card);
        }

        static IEnumerable<T> Drain<T>(Queue<T> items)
        {
            while (items.TryDequeue(out var item)) yield return item;
        }

        var expected = await RenderAsync(characters, buddies);
        var actual = await RenderAsync(Drain(new Queue<ZzzBasicAvatarData>(characters)),
            Drain(new Queue<ZzzBuddyData>(buddies)));
        Assert.That(actual, Is.EqualTo(expected));
    }

    [Test]
    public async Task GetCardAsync_CancelledRoster_DistinguishesOutfitsAndDrainsBuddyLoad()
    {
        static ZzzBasicAvatarData Avatar(string url) => new()
        {
            Id = 1011, Name = "Test", FullName = "Test", CampName = "", Rarity = "S",
            GroupIconPath = "", HollowIconPath = "", RoleSquareUrl = url, AwakenState = ""
        };

        var standard = Avatar("https://example.org/role_1011.png");
        var outfit = Avatar("https://example.org/role_1011_3.png");
        var buddy = new ZzzBuddyData { Id = 1, Name = "Test", Rarity = "S", BangbooSquareUrl = "" };
        var context = new BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
            TestUserId, ([standard, outfit, standard], [buddy, buddy]), GetTestUserGameData());

        using var cancellation = new CancellationTokenSource();
        var avatarLoad = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buddyLoad = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        foreach (var avatar in new[] { standard, outfit })
            repository.Setup(x => x.DownloadFileToStreamAsync(avatar.ToImageName(), cancellation.Token))
                .Returns(avatarLoad.Task);
        repository.Setup(x => x.DownloadFileToStreamAsync(buddy.ToImageName(), cancellation.Token))
            .Returns(buddyLoad.Task);

        var service = new ZzzCharListCardService(Metadata, repository.Object,
            Mock.Of<ILogger<ZzzCharListCardService>>(), CardBenchmarkMetrics.Create());
        var generation = service.GetCardAsync(context, cancellation.Token);
        cancellation.Cancel();
        avatarLoad.SetCanceled(cancellation.Token);
        try
        {
            repository.Verify(x => x.DownloadFileToStreamAsync(standard.ToImageName(), cancellation.Token), Times.Once);
            repository.Verify(x => x.DownloadFileToStreamAsync(outfit.ToImageName(), cancellation.Token), Times.Once);
            repository.Verify(x => x.DownloadFileToStreamAsync(buddy.ToImageName(), cancellation.Token), Times.Once);
            Assert.That(generation.IsCompleted, Is.False);
        }
        finally
        {
            buddyLoad.SetCanceled(cancellation.Token);
        }

        await Assert.CatchAsync<OperationCanceledException>(() => generation);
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
    [TestCase("CharList_TestData_1.json", "BangbooList_TestData_1.json", "CharList_GoldenImage_1.jpg")]
    [TestCase("CharList_TestData_2.json", "BangbooList_TestData_2.json", "CharList_GoldenImage_2.jpg")]
    [TestCase("CharList_TestData_3.json", "BangbooList_TestData_3.json", "CharList_GoldenImage_3.jpg")]
    public async Task GenerateGoldenImage(string charTestDataFile, string bangbooTestDataFile,
        string goldenImageFileName)
    {
        var characterDetail =
            JsonSerializer.Deserialize<ZzzBasicAvatarResponse>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, charTestDataFile)));
        var bangbooDetail =
            JsonSerializer.Deserialize<ZzzBuddyResponse>(
                await File.ReadAllTextAsync(Path.Combine(TestDataPath, bangbooTestDataFile)));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(characterDetail, Is.Not.Null);
            Assert.That(bangbooDetail, Is.Not.Null);
        }

        var profile = GetTestUserGameData();

        var cardContext = new
            BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
                TestUserId, (characterDetail.AvatarList, bangbooDetail.List), profile);

        var image = await m_Service.GetCardAsync(cardContext);

        var fileStream = File.Create(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz", "TestAssets",
        goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();

        Assert.That(image, Is.Not.Null);
    }
}
