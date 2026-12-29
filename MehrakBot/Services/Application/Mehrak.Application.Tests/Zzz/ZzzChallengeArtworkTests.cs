using System.Security.Cryptography;
using System.Text.Json;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz.Annihilation;
using Mehrak.Application.Zzz.Assault;
using Mehrak.Application.Zzz.Defense;
using Mehrak.Application.Zzz.Zenkov;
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
    public async Task Defense_QueuedDownloadsProduceIdenticalCards() =>
        await VerifyQueuedDownloadsAsync(await LoadAsync<ZzzDefenseDataV2>("Shiyu_TestData_1.json"), 16, repository =>
            new ZzzDefenseCardService(repository, NullLogger<ZzzDefenseCardService>.Instance, CardBenchmarkMetrics.Create()));

    [Test]
    public async Task Assault_QueuedDownloadsProduceIdenticalCards() =>
        await VerifyQueuedDownloadsAsync(await LoadAsync<ZzzAssaultData>("Da_TestData_1.json"), 24, repository =>
            new ZzzAssaultCardService(repository, NullLogger<ZzzAssaultCardService>.Instance, CardBenchmarkMetrics.Create()));

    [Test]
    public async Task Zenkov_QueuedDownloadsProduceIdenticalCards()
    {
        var data = ZenkovCardData.From(await LoadAsync<ZzzZenkovData>("Zenkov_TestData_1.json"));
        await VerifyQueuedDownloadsAsync(data, 16, repository =>
            new ZzzZenkovCardService(repository, NullLogger<ZzzZenkovCardService>.Instance, CardBenchmarkMetrics.Create()));
    }

    [Test]
    public async Task Annihilation_QueuedDownloadsKeepBossGradientsIndependent()
    {
        var data = await LoadAsync<ZzzAnnihilationData>("Annihilation_TestData_1.json");
        // The fixture has no boss or medal PNGs. Reuse a portrait as the source for each decode.
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz", "TestAssets", "avatar_1011.png");
        var bytes = await File.ReadAllBytesAsync(path);
        await VerifyQueuedDownloadsAsync(data, 20, repository =>
                new ZzzAnnihilationCardService(repository, NullLogger<ZzzAnnihilationCardService>.Instance,
                    CardBenchmarkMetrics.Create()),
            (_, _) => Task.FromResult<Stream>(new MemoryStream(bytes, 0, bytes.Length, false, true)));
    }

    private static async Task<T> LoadAsync<T>(string fixture)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz", fixture);
        return JsonSerializer.Deserialize<T>(await File.ReadAllTextAsync(path))!;
    }

    private static async Task VerifyQueuedDownloadsAsync<T>(
        T data, int maxConcurrency, Func<IImageRepository, CardServiceBase<T>> create,
        Func<string, CancellationToken, Task<Stream>>? download = null)
    {
        var profile = new GameProfileDto { GameUid = "1300000000", Nickname = "Test", Level = 60 };
        var context = new BaseCardGenerationContext<T>(1, data, profile);
        context.SetParameter("server", Server.Asia);

        download ??= S3TestHelper.Instance.ImageRepository.DownloadFileToStreamAsync;
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        var gate = Task.CompletedTask;
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string key, CancellationToken token) =>
            {
                await gate.WaitAsync(token);
                return await download(key, token);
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
