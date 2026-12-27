#region

using Mehrak.Application.Hsr.EndGame;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Renderers;
using Mehrak.Domain.Image;
using Mehrak.Domain.User.Abstractions;
using Mehrak.GameApi.Hsr.Types;
using Microsoft.Extensions.Logging;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

#endregion

namespace Mehrak.Application.Tests.Hsr.EndGame;

public class HsrEndGameImageLoadingTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task RenderCardAsync_ConcurrentFailures_DrainsBothGroupsAndReportsAvatarFirst(bool failResize)
    {
        var avatar = new HsrEndAvatar { Id = 1, Icon = "", Element = "" };
        var buff = new HsrEndBuff { Id = 2, Icon = "", NameMi18N = "", DescMi18N = "" };
        var node = new HsrEndNodeInformation { Avatars = [avatar], Buff = buff, ChallengeTime = new() };
        var data = new HsrEndInformation
        {
            Groups = [],
            MaxFloor = "",
            AllFloorDetail = [new HsrEndFloorDetail { Name = "", MazeId = 1, Node1 = node }]
        };
        var context = Mock.Of<ICardGenerationContext<HsrEndInformation>>(x => x.Data == data);
        var repository = new Mock<IImageRepository>(MockBehavior.Strict);
        var pending = new TaskCompletionSource<Stream>(TaskCreationOptions.RunContinuationsAsynchronously);
        var avatarError = new IOException("avatar");
        var buffError = new IOException("buff");
        repository.Setup(x => x.DownloadFileToStreamAsync(avatar.ToImageName(), default))
            .Returns(failResize ? Task.FromException<Stream>(avatarError) : pending.Task);
        repository.Setup(x => x.DownloadFileToStreamAsync(buff.ToImageName(), default))
            .Returns(failResize ? pending.Task : Task.FromException<Stream>(buffError));

        var service = new HsrPureFictionCardService(repository.Object,
            Mock.Of<ILogger<HsrPureFictionCardService>>(), Mock.Of<IApplicationMetrics>());
        using var disposables = new DisposableBag();
        using var background = new Image<Rgba32>(32, 32);
        if (failResize) background.Dispose();

        var render = service.RenderCardAsync(background, context, disposables);
        try
        {
            repository.VerifyAll();
            Assert.That(render.IsCompleted, Is.False);
            if (!failResize) Assert.That(background.Width, Is.EqualTo(1950));
        }
        finally
        {
            pending.SetException(failResize ? buffError : avatarError);
        }

        var error = await Assert.ThrowsAsync<IOException>(() => render);
        Assert.That(error, Is.SameAs(avatarError));
    }
}
