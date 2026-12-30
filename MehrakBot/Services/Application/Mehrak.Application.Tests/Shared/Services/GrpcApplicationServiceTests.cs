using Grpc.Core;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Models;
using Mehrak.Application.Shared.Services;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Shared.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Moq.Protected;
using Proto = Mehrak.Domain.Protobuf;

namespace Mehrak.Application.Tests.Shared.Services;

[TestFixture]
public sealed class GrpcApplicationServiceTests
{
    [Test]
    public async Task ExecuteCommand_DispatchesRequestAndReturnsRosterAttachment()
    {
        var handler = new Mock<IApplicationService>();
        handler.Setup(x => x.ExecuteAsync(
                It.Is<IApplicationContext>(c => c.UserId == 42 && c.GetParameter("server") == "Asia"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CommandResult.Success(RosterOutcome.Card(Game.Genshin, "800000001",
                StorageReference.Attachment("roster.jpg"))));

        var result = await ExecuteAsync(handler.Object);

        Assert.That(result.IsSuccess, Is.True);
        Assert.That(result.Roster.GameUid, Is.EqualTo("800000001"));
        Assert.That(result.Roster.Image.SourceType, Is.EqualTo(Proto.AttachmentSourceType.AttachmentStorage));
        Assert.That(result.Roster.Image.StorageFileName, Is.EqualTo("roster.jpg"));
    }

    [Test]
    public async Task ExecuteCommand_WhenClientAlreadyCancelled_ReturnsCancelledStatusWithoutExecuting()
    {
        var handler = new Mock<IApplicationService>();

        var error = await Assert.ThrowsAsync<RpcException>(async () =>
            await ExecuteAsync(handler.Object, new CancellationToken(canceled: true)));

        Assert.That(error!.StatusCode, Is.EqualTo(StatusCode.Cancelled));
        handler.VerifyNoOtherCalls();
    }

    [Test]
    public async Task ExecuteCommand_WhenHandlerThrows_ReturnsUnknownBotError()
    {
        var handler = new Mock<IApplicationService>();
        handler.Setup(x => x.ExecuteAsync(It.IsAny<IApplicationContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Internal failure"));

        var result = await ExecuteAsync(handler.Object);

        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.FailureReason, Is.EqualTo(Proto.CommandFailureReason.BotError));
        Assert.That(result.Error.Code, Is.EqualTo(Proto.CommandErrorCode.Unknown));
        Assert.That(result.OutcomeCase, Is.EqualTo(Proto.CommandResult.OutcomeOneofCase.None));
    }

    private static async Task<Proto.CommandResult> ExecuteAsync(IApplicationService handler,
        CancellationToken cancellationToken = default)
    {
        var request = new Proto.ExecuteRequest
        {
            CommandName = "test-roster",
            DiscordUserId = 42,
            Parameters = { { "server", "Asia" } }
        };
        var call = new Mock<ServerCallContext>();
        call.Protected().SetupGet<CancellationToken>("CancellationTokenCore").Returns(cancellationToken);
        using var provider = new ServiceCollection()
            .AddKeyedSingleton(request.CommandName, handler)
            .BuildServiceProvider();
        using var dispatcher = new CommandDispatcher(Options.Create(new CommandDispatcherConfig { MaxConcurrency = 1 }),
            provider, Mock.Of<IApplicationMetrics>(), NullLogger<CommandDispatcher>.Instance);
        var service = new GrpcApplicationService(dispatcher, NullLogger<GrpcApplicationService>.Instance);

        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            return await service.ExecuteCommand(request, call.Object).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }
}
