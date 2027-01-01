using System.Text.Json;
using Mehrak.Application.Hsr.Anomaly;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Hsr.Types;
using Microsoft.Extensions.Logging;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Mehrak.Application.Tests.Hsr.Anomaly;

internal class HsrAnomalyCardServiceTests
{
    private static readonly string TestDataPath = Path.Combine(AppContext.BaseDirectory, "TestData", "Hsr");
    private static readonly string TestAssetsPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Hsr", "TestAssets");

    private HsrAnomalyCardService m_Service;

    private const string TestNickName = "Test";
    private const string TestUid = "800000000";
    private const ulong TestUserId = 1;

    [SetUp]
    public async Task Setup()
    {
        m_Service = new HsrAnomalyCardService(
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<HsrAnomalyCardService>>(),
            CardBenchmarkMetrics.Create());
        await m_Service.InitializeAsync();
    }

    [Test]
    [TestCase("Anomaly_TestData_1.json", "Anomaly_GoldenImage_1.jpg", "HsrAnomaly_Data1")]
    [TestCase("Anomaly_TestData_2.json", "Anomaly_GoldenImage_2.jpg", "HsrAnomaly_Data2")]
    public async Task GenerateAnomalyCardAsync_MatchesGoldenImage(string fileName, string goldenImageName, string testName)
    {
        using var dataStream = File.OpenRead(Path.Combine(TestDataPath, fileName));
        var data = await JsonSerializer.DeserializeAsync<HsrAnomalyInformation>(dataStream);
        Assert.That(data, Is.Not.Null);

        var cardContext = new BaseCardGenerationContext<HsrAnomalyInformation>(TestUserId, data, GetTestUserGameData());
        cardContext.SetParameter("server", Server.Asia);

        using var image = await m_Service.GetCardAsync(cardContext);

        using var memStream = new MemoryStream();
        await image.CopyToAsync(memStream);
        memStream.Position = 0;
        var bytes = memStream.ToArray();

        var goldenImage = await File.ReadAllBytesAsync(Path.Combine(TestAssetsPath, goldenImageName));

        var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output");
        Directory.CreateDirectory(outputDirectory);
        var outputImagePath = Path.Combine(outputDirectory, $"{testName}_Generated.jpg");
        await File.WriteAllBytesAsync(outputImagePath, bytes);

        // Save golden image to output folder for comparison
        var outputGoldenImagePath = Path.Combine(outputDirectory, $"{testName}_Golden.jpg");
        await File.WriteAllBytesAsync(outputGoldenImagePath, goldenImage);

        Assert.That(bytes, Is.Not.Empty);
        using var goldenStream = new MemoryStream(goldenImage);
        Assert.That(memStream, IsImage.IdenticalTo(goldenStream));
    }

    [Test]
    public async Task RenderCardAsync_CancelQueuedRequest_LeavesOtherArtworkReadsRunning()
    {
        var json = await File.ReadAllTextAsync(Path.Combine(TestDataPath, "Anomaly_TestData_1.json"));
        var data = JsonSerializer.Deserialize<HsrAnomalyInformation>(json)!;
        var context = new BaseCardGenerationContext<HsrAnomalyInformation>(TestUserId, data, GetTestUserGameData());
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return Stream.Null;
            });
        var service = new HsrAnomalyCardService(repository.Object,
            Mock.Of<ILogger<HsrAnomalyCardService>>(), CardBenchmarkMetrics.Create());

        async Task RenderAsync(CancellationToken token)
        {
            using var background = new Image<Rgba32>(1, 1);
            using var disposables = new DisposableBag();
            await service.RenderCardAsync(background, context, disposables, token);
        }

        // Each card needs two avatars, a boss, a buff and a medal. The fifth card queues all five.
        using var active = new CancellationTokenSource();
        using var follower = new CancellationTokenSource();
        var renders = Enumerable.Range(0, 5).Select(_ => RenderAsync(active.Token)).ToArray();
        try
        {
            var waiting = RenderAsync(follower.Token);
            await follower.CancelAsync();
            await Assert.CatchAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.That(repository.Invocations.Count, Is.EqualTo(20));
            Assert.That(renders.All(render => !render.IsCompleted), Is.True);
        }
        finally
        {
            await active.CancelAsync();
            foreach (var render in renders)
                await Assert.CatchAsync<OperationCanceledException>(() => render.WaitAsync(TimeSpan.FromSeconds(10)));
        }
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
    [TestCase("Anomaly_TestData_1.json", "Anomaly_GoldenImage_1.jpg")]
    [TestCase("Anomaly_TestData_2.json", "Anomaly_GoldenImage_2.jpg")]
    public async Task GenerateGoldenImage(string fileName, string goldenImage)
    {
        var data = await JsonSerializer.DeserializeAsync<HsrAnomalyInformation>(File.OpenRead(Path.Combine(TestDataPath, fileName)));
        Assert.That(data, Is.Not.Null);

        var cardContext = new BaseCardGenerationContext<HsrAnomalyInformation>(TestUserId, data, GetTestUserGameData());
        cardContext.SetParameter("server", Server.Asia);

        await using var image = await m_Service.GetCardAsync(cardContext);

        using var fileStream = File.Create(Path.Combine(TestAssetsPath, goldenImage));
        await image.CopyToAsync(fileStream);
        await fileStream.FlushAsync();
    }
}
