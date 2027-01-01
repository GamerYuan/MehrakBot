#region

using System.Text.Json;
using System.Text.Json.Serialization;
using Mehrak.Application.Hsr.CharList;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Hsr.Types;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Hsr.CharList;

[Parallelizable(ParallelScope.Fixtures)]
public class HsrCharListCardServiceTests
{
    private HsrCharListCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    [SetUp]
    public async Task Setup()
    {
        m_Service = new HsrCharListCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<HsrCharListCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.LoadStaticResourcesAsync();
    }

    [Test]
    [TestCase("CharList_TestData_1.json")]
    public async Task GetCharListCardAsync_TestData_MatchesGoldenImage(string filename)
    {
        var testData = await
            JsonSerializer.DeserializeAsync<HsrBasicCharacterData>(
                File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData",
                    "Hsr", filename)), JsonOptions);
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
                "TestAssets", filename.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<IEnumerable<HsrCharacterInformation>>(TestUserId, testData!.AvatarList!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        MemoryStream memoryStream = new();
        await image.CopyToAsync(memoryStream);
        memoryStream.Position = 0;
        var bytes = memoryStream.ToArray();

        // Save generated image to output folder for comparison
        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory,
            $"HsrCharList_Data{Path.GetFileNameWithoutExtension(filename).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"HsrCharList_Data{Path.GetFileNameWithoutExtension(filename).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream), "Generated image should match the golden image");
    }

    [Test]
    public async Task GetCardAsync_WeaponFails_LoadsRepeatedAvatarOnceAndReportsWeaponError()
    {
        var data = JsonSerializer.Deserialize<HsrBasicCharacterData>(
            await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr", "CharList_TestData_1.json")),
            JsonOptions)!;
        var character = data.AvatarList.First(x => x.Equip is not null);
        var weaponName = character.Equip!.ToIconImageName();
        var avatarName = character.ToAvatarImageName();
        var avatar = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.DownloadFileToStreamAsync(weaponName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ImageNotFoundException(weaponName));
        repository.Setup(x => x.DownloadFileToStreamAsync(avatarName, It.IsAny<CancellationToken>()))
            .Returns(avatar.Task);

        var service = new HsrCharListCardService(repository.Object,
            Mock.Of<ILogger<HsrCharListCardService>>(), CardBenchmarkMetrics.Create());
        var context = new BaseCardGenerationContext<IEnumerable<HsrCharacterInformation>>(
            TestUserId, [character, character], GetTestUserGameData());
        var generation = service.GetCardAsync(context);
        try
        {
            repository.Verify(x => x.DownloadFileToStreamAsync(weaponName, It.IsAny<CancellationToken>()), Times.Once);
            repository.Verify(x => x.DownloadFileToStreamAsync(avatarName, It.IsAny<CancellationToken>()), Times.Once);
            Assert.That(generation.IsCompleted, Is.False);
        }
        finally
        {
            avatar.SetException(new ImageNotFoundException(avatarName));
        }

        var error = await Assert.ThrowsAsync<ImageNotFoundException>(() => generation);
        Assert.That(error.FileName, Is.EqualTo(weaponName));
    }

    [Test]
    public async Task GetCardAsync_ConcurrentRosters_MatchEachUsersSequentialBytes()
    {
        await using var file = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr",
            "CharList_TestData_1.json"));
        var roster = (await JsonSerializer.DeserializeAsync<HsrBasicCharacterData>(file, JsonOptions))!.AvatarList!;

        async Task<byte[]> RenderAsync(int index)
        {
            var profile = new GameProfileDto { GameUid = (800000000 + index).ToString(), Nickname = TestNickName, Level = 60 };
            var context = new BaseCardGenerationContext<IEnumerable<HsrCharacterInformation>>(
                (ulong)index, roster, profile);
            context.SetParameter("server", Server.Asia);

            await using var card = await m_Service.GetCardAsync(context);
            Assert.That(card.Position, Is.Zero);
            using var bytes = new MemoryStream();
            await card.CopyToAsync(bytes);
            return bytes.ToArray();
        }

        var first = await RenderAsync(1);
        var second = await RenderAsync(2);
        Assert.That(first.AsSpan().SequenceEqual(second), Is.False);

        var concurrent = await Task.WhenAll(RenderAsync(1), RenderAsync(2), RenderAsync(1), RenderAsync(2));
        for (var i = 0; i < concurrent.Length; i++)
            Assert.That(concurrent[i].AsSpan().SequenceEqual(i % 2 == 0 ? first : second), Is.True,
                $"Roster {i} differed from its sequential render");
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
    [TestCase("CharList_TestData_1.json", "CharList_GoldenImage_1.jpg")]
    public async Task GenerateGoldenImage(string testDataFileName, string goldenImageFileName)
    {
        var testData = await
            JsonSerializer.DeserializeAsync<HsrBasicCharacterData>(File.OpenRead(
                Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr", testDataFileName)), JsonOptions);
        Assert.That(testData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<IEnumerable<HsrCharacterInformation>>(TestUserId, testData!.AvatarList!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        await using var fileStream =
            File.Create(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr", "TestAssets", goldenImageFileName));

        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();

        Assert.That(image, Is.Not.Null);
    }
}
