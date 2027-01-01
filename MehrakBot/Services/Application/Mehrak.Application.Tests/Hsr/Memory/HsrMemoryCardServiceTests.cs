#region

using System.Text.Json;
using Mehrak.Application.Hsr.Memory;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Hsr.Types;
using Microsoft.Extensions.Logging;
using Moq;

#endregion

namespace Mehrak.Application.Tests.Hsr.Memory;

[Parallelizable(ParallelScope.Fixtures)]
public class HsrMemoryCardServiceTests
{
    private HsrMemoryCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;

    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData");

    [SetUp]
    public async Task Setup()
    {
        m_Service = new HsrMemoryCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<HsrMemoryCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [TearDown]
    public void TearDown() => m_Service?.Dispose();

    [Test]
    public async Task GetCardAsync_ConcurrentLayoutsMatchIndependentRenders()
    {
        async Task<byte[]> RenderAsync(int id, string nickname)
        {
            var json = await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Hsr", $"Moc_TestData_{id}.json"));
            var data = JsonSerializer.Deserialize<HsrMemoryInformation>(json)!;
            var profile = new GameProfileDto { GameUid = TestUid, Nickname = nickname, Level = 70 };
            var context = new BaseCardGenerationContext<HsrMemoryInformation>(TestUserId, data, profile);
            context.SetParameter("server", Server.Asia);
            await using var stream = await m_Service.GetCardAsync(context);
            return await System.Security.Cryptography.SHA256.HashDataAsync(stream);
        }

        var cases = new[] { (1, "First"), (7, "Second"), (1, "Third"), (3, "Fourth") };
        var concurrent = await Task.WhenAll(cases.Select(c => RenderAsync(c.Item1, c.Item2)));
        Assert.That(concurrent[0], Is.Not.EqualTo(concurrent[2]));
        for (var i = 0; i < cases.Length; i++)
        {
            var (id, nickname) = cases[i];
            Assert.That(concurrent[i], Is.EqualTo(await RenderAsync(id, nickname)));
        }
    }

    [Test]
    [TestCase("Moc_TestData_1.json")]
    [TestCase("Moc_TestData_2.json")]
    [TestCase("Moc_TestData_3.json")]
    [TestCase("Moc_TestData_4.json")]
    [TestCase("Moc_TestData_5.json")]
    [TestCase("Moc_TestData_6.json")]
    [TestCase("Moc_TestData_7.json")]
    [TestCase("Moc_TestData_8.json")]
    [TestCase("Moc_TestData_9.json")]
    public async Task GetTheaterCardAsync_AllTestData_MatchesGoldenImage(string testDataFileName)
    {
        var testData =
            await JsonSerializer.DeserializeAsync<HsrMemoryInformation>(
                File.OpenRead(Path.Combine(TestDataPath, "Hsr", testDataFileName)));
        Assert.That(testData, Is.Not.Null, "Test data should not be null");

        var goldenImage =
            await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr",
                "TestAssets", testDataFileName.Replace("TestData", "GoldenImage").Replace(".json", ".jpg")));

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrMemoryInformation>(TestUserId, testData!, userGameData);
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
            $"HsrMoc_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory,
            $"HsrMoc_Data{Path.GetFileNameWithoutExtension(testDataFileName).Last()}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memoryStream, IsImage.IdenticalTo(goldenStream));
    }

    [Test]
    public async Task GetCardAsync_DuplicateAndUnknownFloors_UsesFirstMatchingRecord()
    {
        await using var file = File.OpenRead(Path.Combine(TestDataPath, "Hsr", "Moc_TestData_6.json"));
        var data = (await JsonSerializer.DeserializeAsync<HsrMemoryInformation>(file))!;
        var context = new BaseCardGenerationContext<HsrMemoryInformation>(TestUserId, data, GetTestUserGameData());
        context.SetParameter("server", Server.Asia);

        await using var original = await m_Service.GetCardAsync(context);
        var floors = data.AllFloorDetail!;
        var first = floors.Single();
        floors.Add(new FloorDetail { Name = first.Name, IsFast = !first.IsFast, StarNum = first.StarNum + 1 });
        floors.Add(new FloorDetail { Name = "Unknown" });
        floors.Add(new FloorDetail { Name = "Out of range (XIII)" });

        await using var repeated = await m_Service.GetCardAsync(context);
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        await original.CopyToAsync(expected);
        await repeated.CopyToAsync(actual);
        Assert.That(actual.ToArray(), Is.EqualTo(expected.ToArray()));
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

    [Explicit]
    [Test]
    [TestCase("Moc_TestData_1.json", "Moc_GoldenImage_1.jpg")]
    [TestCase("Moc_TestData_2.json", "Moc_GoldenImage_2.jpg")]
    [TestCase("Moc_TestData_3.json", "Moc_GoldenImage_3.jpg")]
    [TestCase("Moc_TestData_4.json", "Moc_GoldenImage_4.jpg")]
    [TestCase("Moc_TestData_5.json", "Moc_GoldenImage_5.jpg")]
    [TestCase("Moc_TestData_6.json", "Moc_GoldenImage_6.jpg")]
    [TestCase("Moc_TestData_7.json", "Moc_GoldenImage_7.jpg")]
    [TestCase("Moc_TestData_8.json", "Moc_GoldenImage_8.jpg")]
    [TestCase("Moc_TestData_9.json", "Moc_GoldenImage_9.jpg")]
    public async Task GenerateGoldenImage(string testDataFileName, string goldenImageFileName)
    {
        var testData = await JsonSerializer.DeserializeAsync<HsrMemoryInformation>(
            File.OpenRead(Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr", testDataFileName)));
        Assert.That(testData, Is.Not.Null);

        var userGameData = GetTestUserGameData();

        var cardContext = new BaseCardGenerationContext<HsrMemoryInformation>(TestUserId, testData!, userGameData);
        cardContext.SetParameter("server", Server.Asia);

        var image = await m_Service.GetCardAsync(cardContext);

        await using var fileStream = File.Create(
            Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr", "TestAssets", goldenImageFileName));
        await image.CopyToAsync(fileStream);
        await image.FlushAsync();

        Assert.That(image, Is.Not.Null);
    }
}
