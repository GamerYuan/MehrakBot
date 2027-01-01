using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services;
using Mehrak.Domain.Character;
using Mehrak.Domain.Character.Models;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Shared.Common;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Mehrak.Application.Tests.Shared;

[TestFixture]
public sealed class CardCacheFingerprintTests
{
    [Test]
    public void CardName_MatchesExistingCacheEntryWithUnicodeInputs()
    {
        var profile = new GameProfileDto { GameUid = "uid_星", Nickname = "Paimon 🌙", Level = 60 };

        var name = TestAttachmentService.BuildName("genshin", "abyss", "v1", new[] { 1, 2, 3 }, profile,
            new { Floor = 12 });

        Assert.That(name, Is.EqualTo("40eaf20d4ec1153c8052a1eed4675b6de5425b869e0253c52f0859ac34e9040c.jpg"));
    }

    [Test]
    public void CardName_MatchesLegacyHashAcrossMultipleJsonBuffers()
    {
        var profile = new GameProfileDto { GameUid = "uid_星", Nickname = "March 🌙", Level = 70 };
        var data = Enumerable.Repeat("星穹列车 🚂", 8192).ToArray();
        var inputs = new { Floor = 12 };
        var fingerprint = new CardRenderFingerprint<string[]>(1, "hsr", "memory", "v1", profile.GameUid,
            profile.Nickname, profile.Level, data, inputs);
        var json = JsonSerializer.SerializeToUtf8Bytes(fingerprint);
        Assert.That(json.Length, Is.GreaterThan(256 * 1024));
        byte[] legacyBytes = [.. Encoding.UTF8.GetBytes(profile.GameUid + "_"), .. json];
        var expected = $"{Convert.ToHexStringLower(SHA256.HashData(legacyBytes))}.jpg";

        var name = TestAttachmentService.BuildName("hsr", "memory", "v1", data, profile, inputs);

        Assert.That(name, Is.EqualTo(expected));
    }

    [TestCase(null, "fe1471e3a970d9a216fe512a3bd2f83105efa384b64dcc5648ad0d3bfdfd88eb.png")]
    [TestCase("", "e3790b524f046547f48de56b7e0770513950fa1a7e5339e2df7059ef032f3136.png")]
    [TestCase("ö_雪", "f9bd36354e6f8710c97786d488562d04030cd922a4c6602d205e7b735e2750e3.png")]
    public void AttachmentName_PreservesOptionalSuffix(string? extraData, string expected)
    {
        Assert.That(TestAttachmentService.BuildAttachmentName(extraData), Is.EqualTo(expected));
    }

    [Test]
    public void UnchangedInputs_ReuseTheSameName()
    {
        var profile = new GameProfileDto { GameUid = "uid", Nickname = "Traveler", Level = 60 };

        var first = TestAttachmentService.BuildName("genshin", "abyss", "v1", new { Score = 100 }, profile,
            new { Floor = 12, ConstMap = new SortedDictionary<int, int> { [1] = 6 } });
        var second = TestAttachmentService.BuildName("genshin", "abyss", "v1", new { Score = 100 }, profile,
            new { Floor = 12, ConstMap = new SortedDictionary<int, int> { [1] = 6 } });

        Assert.That(second, Is.EqualTo(first));
    }

    [Test]
    public void ProfileAndAuxiliaryInputs_ChangeTheName()
    {
        var profile = new GameProfileDto { GameUid = "uid", Nickname = "Traveler", Level = 60 };
        var data = new { Score = 100 };
        var inputs = new { CharMap = new[] { new { Id = 1, Level = 60, Rank = 2 } } };

        var profileChanged = TestAttachmentService.BuildName("zzz", "tower", "v1", data,
            new GameProfileDto { GameUid = profile.GameUid, Nickname = "Aether", Level = profile.Level }, inputs);
        var auxiliaryChanged = TestAttachmentService.BuildName("zzz", "tower", "v1", data, profile,
            new { CharMap = new[] { new { Id = 1, Level = 61, Rank = 2 } } });
        var rendererChanged = TestAttachmentService.BuildName("zzz", "tower", "v2", data, profile, inputs);

        Assert.Multiple(() =>
        {
            Assert.That(profileChanged, Is.Not.EqualTo(TestAttachmentService.BuildName("zzz", "tower", "v1", data, profile, inputs)));
            Assert.That(auxiliaryChanged, Is.Not.EqualTo(TestAttachmentService.BuildName("zzz", "tower", "v1", data, profile, inputs)));
            Assert.That(rendererChanged, Is.Not.EqualTo(TestAttachmentService.BuildName("zzz", "tower", "v1", data, profile, inputs)));
        });
    }

    [Test]
    public async Task PortraitFallback_UsesStockIdentity_AndAllowsCustomRecovery()
    {
        var uploadId = Guid.NewGuid();
        var active = new ActivePortrait(
            "portraits/custom.jpg",
            uploadId,
            new UserPortraitConfigDto { TargetScale = 1.2f });
        var stockConfig = new CharacterPortraitConfig { OffsetX = 10 };
        var portraitService = new Mock<IUserPortraitService>();
        portraitService.Setup(x => x.GetPortraitImageAsync(
                1,
                active.Key,
                uploadId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => null);

        var fallback = await PortraitResolutionHelper.ResolveActivePortraitAsync(
            portraitService.Object, 1, active, () => Task.FromResult<CharacterPortraitConfig?>(stockConfig));

        portraitService.Setup(x => x.GetPortraitImageAsync(
                1,
                active.Key,
                uploadId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AttachmentDownloadResult(new MemoryStream([1]), "image/jpeg"));
        var recovered = await PortraitResolutionHelper.ResolveActivePortraitAsync(
            portraitService.Object, 1, active, () => Task.FromResult<CharacterPortraitConfig?>(stockConfig));

        var profile = new GameProfileDto { GameUid = "uid", Nickname = "Player", Level = 60 };
        var stockName = TestAttachmentService.BuildName("genshin", "character", "v1", "data", profile,
            new { Portrait = fallback.Config });
        var customName = TestAttachmentService.BuildName("genshin", "character", "v1", "data", profile,
            new { Portrait = active });
        var changedStockName = TestAttachmentService.BuildName("genshin", "character", "v1", "data", profile,
            new { Portrait = new CharacterPortraitConfig { OffsetX = 11 } });

        Assert.Multiple(() =>
        {
            Assert.That(fallback.UsedStockFallback, Is.True);
            Assert.That(recovered.UsedStockFallback, Is.False);
            Assert.That(recovered.ImageStream, Is.Not.Null);
            Assert.That(stockName, Is.Not.EqualTo(customName));
            Assert.That(stockName, Is.Not.EqualTo(changedStockName));
        });

        await recovered.ImageStream!.DisposeAsync();
    }

    [TestCase("unknown", CommandErrorCode.Unknown, CommandFailureReason.Unknown, 1)]
    [TestCase("command", CommandErrorCode.Unknown, CommandFailureReason.BotError, 1)]
    [TestCase("image", CommandErrorCode.ImageUpdateFailed, CommandFailureReason.BotError, 3)]
    [TestCase("auth", CommandErrorCode.AuthenticationRequired, CommandFailureReason.AuthError, 1)]
    [TestCase("timeout", CommandErrorCode.Timeout, CommandFailureReason.Timeout, 1)]
    [TestCase("cancelled", CommandErrorCode.Cancelled, CommandFailureReason.Cancelled, 1)]
    public async Task AttachmentErrors_AreSafeAndPreserveRetries(string kind, CommandErrorCode code,
        CommandFailureReason reason, int attempts)
    {
        using var cancellation = new CancellationTokenSource();
        var service = new ThrowingAttachmentService(kind, cancellation);
        var result = await service.ExecuteAsync(Mock.Of<IApplicationContext>(), cancellation.Token);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(code));
            Assert.That(result.FailureReason, Is.EqualTo(reason));
            Assert.That(result.Error.Message, Does.Not.Contain("untrusted exception text"));
            Assert.That(service.Attempts, Is.EqualTo(attempts));
        });
    }

    private sealed class ThrowingAttachmentService(string kind, CancellationTokenSource cancellation)
        : BaseAttachmentApplicationService(null!, null!, null!, NullLogger<BaseAttachmentApplicationService>.Instance)
    {
        public int Attempts { get; private set; }
        protected override Task<CommandResult> ExecuteCommandAsync(IApplicationContext context,
            CancellationToken cancellationToken = default)
        {
            Attempts++;
            if (kind == "cancelled") cancellation.Cancel();
            throw kind switch
            {
                "command" => new CommandException("untrusted exception text"),
                "image" => new ImageNotFoundException("untrusted exception text"),
                "auth" => new UnauthorizedAccessException("untrusted exception text"),
                "timeout" or "cancelled" => new OperationCanceledException("untrusted exception text"),
                _ => new InvalidOperationException("untrusted exception text")
            };
        }
    }

    private sealed class TestAttachmentService : BaseAttachmentApplicationService
    {
        private TestAttachmentService() : base(null!, null!, null!, null!)
        { }

        public static string BuildAttachmentName(string? extraData) =>
            GetFileName("hello_🌙", "png", "uid_星", extraData);

        public static string BuildName<TData>(
            string game,
            string mode,
            string rendererVersion,
            TData data,
            GameProfileDto profile,
            object? effectiveInputs = null) =>
            GetCardFileName(game, mode, rendererVersion, data, profile, effectiveInputs);

        protected override Task<CommandResult> ExecuteCommandAsync(
            IApplicationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult.Success(DailyCheckInOutcome.Empty()));
    }
}
