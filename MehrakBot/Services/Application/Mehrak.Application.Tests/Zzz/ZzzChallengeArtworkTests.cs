using System.Security.Cryptography;
using System.Text.Json;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Assault;
using Mehrak.Application.Zzz.Defense;
using Mehrak.Domain.Image;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Mehrak.Application.Tests.Zzz;

public sealed class ZzzChallengeArtworkTests
{
    [Test]
    public Task Defense_QueuedDownloadsProduceIdenticalCards() =>
        VerifyQueuedDownloadsAsync<ZzzDefenseDataV2>("Shiyu_TestData_1.json", 16, repository =>
            new ZzzDefenseCardService(repository, NullLogger<ZzzDefenseCardService>.Instance, CardBenchmarkMetrics.Create()));

    [Test]
    public Task Assault_QueuedDownloadsProduceIdenticalCards() =>
        VerifyQueuedDownloadsAsync<ZzzAssaultData>("Da_TestData_1.json", 24, repository =>
            new ZzzAssaultCardService(repository, NullLogger<ZzzAssaultCardService>.Instance, CardBenchmarkMetrics.Create()));

    private static async Task VerifyQueuedDownloadsAsync<T>(
        string fixture, int maxConcurrency, Func<IImageRepository, CardServiceBase<T>> create)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz", fixture);
        var data = JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path))!;
        var profile = new GameProfileDto { GameUid = "1300000000", Nickname = "Test", Level = 60 };
        var context = new BaseCardGenerationContext<T>(1, data, profile);
        context.SetParameter("server", Server.Asia);

        var images = S3TestHelper.Instance.ImageRepository;
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        var gate = Task.CompletedTask;
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string key, CancellationToken token) =>
            {
                await gate.WaitAsync(token);
                return await images.DownloadFileToStreamAsync(key, token);
            });
        var service = create(repository.Object);
        await service.InitializeAsync();

        async Task<byte[]> RenderAsync()
        {
            await using var stream = await service.GetCardAsync(context);
            return await SHA256.HashDataAsync(stream);
        }

        repository.Invocations.Clear();
        var expected = await RenderAsync();
        var readsPerCard = repository.Invocations.Count;

        // Hold the first downloads until every render has submitted its artwork requests.
        repository.Invocations.Clear();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        gate = release.Task;
        var renders = Enumerable.Range(0, 6).Select(_ => RenderAsync()).ToArray();
        var activeReads = repository.Invocations.Count;
        release.SetResult();
        var digests = await Task.WhenAll(renders).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.That(activeReads, Is.EqualTo(maxConcurrency));
        Assert.That(repository.Invocations.Count, Is.LessThan(readsPerCard * renders.Length));
        foreach (var digest in digests)
            Assert.That(digest, Is.EqualTo(expected));
    }
}
