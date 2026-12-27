#region

using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Mehrak.Bot.Shared.Abstractions;
using Mehrak.Bot.Shared.Services;
using Mehrak.Bot.Tests.TestUtils;
using Mehrak.Domain.Cache;
using Mehrak.Domain.Cache.Abstractions;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Models;
using Mehrak.Infrastructure.Shared;
using Mehrak.Infrastructure.User;
using Mehrak.Infrastructure.User.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;
using NetCord;
using NetCord.JsonModels;
using NetCord.Rest;
using NetCord.Services;

#endregion

namespace Mehrak.Bot.Tests.Auth;

[Parallelizable(ParallelScope.Self)]
public class AuthenticationMiddlewareServiceTests
{
    private Mock<ICacheService> m_MockCacheService = null!;
    private Mock<IEncryptionService> m_MockEncryptionService = null!;
    private Mock<ILogger<AuthenticationMiddlewareService>> m_MockLogger = null!;
    private Mock<IPassphraseAttemptRateLimiter> m_MockPassphraseLimiter = null!;
    private AuthenticationMiddlewareService m_Service = null!;
    private TestDbContextFactory? m_DbFactory;

    private const ulong TestUserId = 123456789UL;
    private const ulong TestLtUid = 987654321UL;
    private const int TestProfileId = 1;
    private const string TestPassphrase = "test-passphrase-123";
    private const string TestLToken = "test-ltoken-value";
    private const string TestEncryptedToken = "encrypted-token-base64";

    [SetUp]
    public void Setup()
    {
        m_MockCacheService = new Mock<ICacheService>();
        m_MockEncryptionService = new Mock<IEncryptionService>();
        m_MockLogger = new Mock<ILogger<AuthenticationMiddlewareService>>();
        m_MockPassphraseLimiter = new Mock<IPassphraseAttemptRateLimiter>();
        // Reservation succeeds by default; individual tests override for blocked paths.
        m_MockPassphraseLimiter.Setup(x => x.TryReserveAttemptAsync(It.IsAny<ulong>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid().ToString());
        m_MockPassphraseLimiter.Setup(x => x.ReleaseReservationAsync(It.IsAny<ulong>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        InitializeService();
    }

    [TearDown]
    public void TearDown()
    {
        m_MockCacheService.Reset();
        m_MockEncryptionService.Reset();
        m_MockLogger.Reset();
        m_MockPassphraseLimiter.Reset();
        m_DbFactory?.Dispose();
    }

    #region GetAuthenticationAsync Tests

    [Test]
    public async Task GetAuthenticationAsync_UserNotFound_ReturnsNotFound()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, null!, new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        // Act
        var result = await m_Service.GetAuthenticationAsync(request);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("User account not found"));
            Assert.That(result.Status, Is.EqualTo(AuthStatus.NotFound));
        });
    }

    [Test]
    public async Task GetAuthenticationAsync_ProfileNotFound_ReturnsNotFound()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, null!, new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);
        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(new UserModel
            {
                Id = (long)TestUserId,
                Timestamp = DateTime.UtcNow
            });
        });

        // Act
        var result = await m_Service.GetAuthenticationAsync(request);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("No profiles found"));
            Assert.That(result.Status, Is.EqualTo(AuthStatus.NotFound));
        });
    }

    [Test]
    public async Task GetAuthenticationAsync_ProfileDeletedAfterDefer_ReturnsFollowupNotFoundWithoutCaching()
    {
        InitializeService(db => db.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken)));
        var modalSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = false;

        var commandContext = CreateContext(() =>
        {
            modalSent.SetResult();
            return Task.FromResult<InteractionCallbackResponse?>(null);
        });
        var modalContext = CreateContext(() =>
        {
            deferred = true;
            return Task.FromResult<InteractionCallbackResponse?>(null);
        });
        m_MockEncryptionService.Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Callback(() =>
            {
                Assert.That(deferred, Is.True, "The modal submission must be acknowledged before decryption");
                using var scope = m_DbFactory!.ScopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<UserDbContext>();
                db.UserProfiles.Remove(db.UserProfiles.Single());
                db.SaveChanges();
            })
            .Returns(TestLToken);

        var authTask = m_Service.GetAuthenticationAsync(new AuthenticationRequest(commandContext, TestProfileId));
        await modalSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var guid = GetAuthenticationGuids(m_Service).Single();
        Assert.That(m_Service.NotifyAuthenticate(new AuthenticationResponse(TestUserId, guid, TestPassphrase, modalContext)), Is.True);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AuthStatus.NotFound));
            Assert.That(result.ResponsePhase, Is.EqualTo(AuthenticationResponsePhase.Followup));
            Assert.That(result.Context, Is.SameAs(modalContext));
            Assert.That(result.ErrorMessage, Is.EqualTo("No profiles found. Please add a profile first."));
        });
        m_MockCacheService.Verify(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()), Times.Never);
        m_MockPassphraseLimiter.Verify(x => x.ReleaseReservationAsync(TestUserId, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.That(m_Service.NotifyAuthenticate(new AuthenticationResponse(TestUserId, guid, TestPassphrase, modalContext)), Is.False);
    }

    [Test]
    public async Task GetAuthenticationAsync_TokenInCache_ReturnsSuccess()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync(new BotUnlockTicket(
                AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken), TestLToken, DateTimeOffset.UtcNow));

        // Act
        var result = await m_Service.GetAuthenticationAsync(request);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
            Assert.That(result.UserId, Is.EqualTo(TestUserId));
            Assert.That(result.LtUid, Is.EqualTo(TestLtUid));
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Success));
            Assert.That(result.User, Is.Not.Null);
            Assert.That(result.User!.Id, Is.EqualTo(TestUserId));
            Assert.That(result.User.Profiles?.FirstOrDefault()?.LtUid, Is.EqualTo(TestLtUid));
        });

        m_MockCacheService.Verify(x => x.GetAsync<BotUnlockTicket>(cacheKey), Times.Once);
        m_MockEncryptionService.Verify(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_DecryptionSuccess_ReturnsSuccessAndCachesToken()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockCacheService
            .Setup(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()))
            .Returns(Task.CompletedTask);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Returns(TestLToken);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        var notifyResult = m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(notifyResult, Is.True);
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
            Assert.That(result.UserId, Is.EqualTo(TestUserId));
            Assert.That(result.LtUid, Is.EqualTo(TestLtUid));
            Assert.That(result.Context, Is.EqualTo(mockContext.Object));
            Assert.That(result.User, Is.Not.Null);
            Assert.That(result.User!.Id, Is.EqualTo(TestUserId));
        });

        m_MockCacheService.Verify(
            x => x.SetAsync(It.Is<ICacheEntry<BotUnlockTicket>>(entry =>
                entry.Key == cacheKey &&
                entry.Value.LToken == TestLToken &&
                entry.Value.CredentialHash ==
                    AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken) &&
                entry.ExpirationTime == TimeSpan.FromMinutes(10))),
            Times.Once);
    }

    [Test]
    public async Task GetAuthenticationAsync_RotatedCredential_DropsStaleCacheEntryAndRequiresFreshPassphrase()
    {
        // A Dashboard-side rotation must invalidate the Bot entry: the cached
        // ticket is bound to the pre-rotation cipher, so the hit is dropped
        // and the caller falls through to the passphrase flow.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        const string rotatedEncryptedToken = "rotated-encrypted-token-base64";
        const string rotatedLToken = "rotated-ltoken-value";

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, rotatedEncryptedToken));
        });

        // Stale entry cached before the rotation, bound to the old cipher.
        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync(new BotUnlockTicket(
                AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken), TestLToken, DateTimeOffset.UtcNow));

        m_MockCacheService
            .Setup(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()))
            .Returns(Task.CompletedTask);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(rotatedEncryptedToken, TestPassphrase))
            .Returns(rotatedLToken);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: the stale plaintext is never served; fresh auth succeeds
        // with the post-rotation token and the stale entry was dropped.
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(rotatedLToken));
        });

        m_MockCacheService.Verify(x => x.RemoveAsync(cacheKey), Times.Once);
        m_MockCacheService.Verify(
            x => x.SetAsync(It.Is<ICacheEntry<BotUnlockTicket>>(entry =>
                entry.Key == cacheKey &&
                entry.Value.LToken == rotatedLToken &&
                entry.Value.CredentialHash ==
                    AuthenticationMiddlewareService.ComputeHash(rotatedEncryptedToken) &&
                entry.ExpirationTime == TimeSpan.FromMinutes(10))),
            Times.Once);
    }

    [Test]
    public async Task GetAuthenticationAsync_CredentialRotatedInFlight_RefusesWithoutRepopulatingCache()
    {
        // A rotation landing between the passphrase check and the cache write
        // must not repopulate the cache with stale credentials.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        // Decrypt succeeds against the pre-rotation cipher, then the stored
        // credential is rotated before the service re-reads it.
        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Callback(() =>
            {
                using var scope = m_DbFactory!.ScopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<UserDbContext>();
                var profile = db.UserProfiles.Single(p =>
                    p.UserId == (long)TestUserId && p.ProfileId == TestProfileId);
                profile.LToken = "inflight-rotated-encrypted-token";
                db.SaveChanges();
            })
            .Returns(TestLToken);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert: fail closed and never cache the stale plaintext.
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("changed during authentication"));
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Failure));
        });

        m_MockCacheService.Verify(
            x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()),
            Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_RevocationEpochNewerThanTicket_DropsStaleEntry()
    {
        // A logout or mass revocation in another process publishes a watermark
        // newer than this ticket: the entry must be dropped even though the
        // stored cipher is unchanged, forcing a fresh passphrase check.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync(new BotUnlockTicket(
                AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken),
                TestLToken,
                DateTimeOffset.UtcNow.AddHours(-1)));
        m_MockCacheService
            .Setup(x => x.GetAsync<string>(CacheKeys.RevokeEpoch(TestUserId)))
            .ReturnsAsync(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString());
        m_MockCacheService
            .Setup(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()))
            .Returns(Task.CompletedTask);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Returns(TestLToken);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
        });

        m_MockCacheService.Verify(x => x.RemoveAsync(cacheKey), Times.Once);
    }

    [Test]
    public async Task GetAuthenticationAsync_RevocationEpochOlderThanTicket_AllowsCacheHit()
    {
        // A watermark predating the ticket (an older logout) must not disturb
        // a newer unlock.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync(new BotUnlockTicket(
                AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken),
                TestLToken,
                DateTimeOffset.UtcNow));
        m_MockCacheService
            .Setup(x => x.GetAsync<string>(CacheKeys.RevokeEpoch(TestUserId)))
            .ReturnsAsync(DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeMilliseconds().ToString());

        var result = await m_Service.GetAuthenticationAsync(request);

        Assert.That(result.IsSuccess, Is.True);
        m_MockCacheService.Verify(x => x.RemoveAsync(cacheKey), Times.Never);
        m_MockEncryptionService.Verify(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_RevocationWatermarkUnreadable_FailsOpenToCacheHit()
    {
        // Revocation is best-effort: a storage outage degrades freshness,
        // not availability.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var cacheKey = CacheKeys.BotLToken(TestUserId, TestLtUid);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(cacheKey))
            .ReturnsAsync(new BotUnlockTicket(
                AuthenticationMiddlewareService.ComputeHash(TestEncryptedToken),
                TestLToken,
                DateTimeOffset.UtcNow));
        m_MockCacheService
            .Setup(x => x.GetAsync<string>(CacheKeys.RevokeEpoch(TestUserId)))
            .ThrowsAsync(new InvalidOperationException("Redis unavailable"));

        var result = await m_Service.GetAuthenticationAsync(request);

        Assert.That(result.IsSuccess, Is.True);
    }

    [Test]
    public async Task GetAuthenticationAsync_DecryptionCorruptedData_ReturnsFailureWithoutCachingOrRateLimiting()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Throws(new CryptographicException("Decryption failed: payload too short"));

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        var notifyResult = m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(notifyResult, Is.True);
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("corrupted"));
        });

        m_MockEncryptionService.Verify(x => x.Decrypt(TestEncryptedToken, TestPassphrase), Times.Once);
        m_MockCacheService.Verify(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()), Times.Never);
        m_MockPassphraseLimiter.Verify(x => x.RecordFailureAsync(It.IsAny<ulong>()), Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_WhenReservationBlocked_ReturnsFailureWithoutDecrypting()
    {
        // The atomic reservation blocks before expensive PBKDF2 work.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockPassphraseLimiter
            .Setup(x => x.TryReserveAttemptAsync(TestUserId, It.IsAny<System.Threading.CancellationToken>()))
            .ReturnsAsync((string?)null);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("Too many incorrect attempts"));
        });

        m_MockEncryptionService.Verify(x => x.Decrypt(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        m_MockCacheService.Verify(x => x.SetAsync(It.IsAny<ICacheEntry<BotUnlockTicket>>()), Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_WrongPassphrase_KeepsReservationWithoutSeparateRecord()
    {
        // The reservation itself is the failure record; no second write.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Throws(new AuthenticationTagMismatchException());

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.ErrorMessage, Does.Contain("Incorrect passphrase"));
        });

        m_MockPassphraseLimiter.Verify(x => x.RecordFailureAsync(It.IsAny<ulong>(), It.IsAny<System.Threading.CancellationToken>()), Times.Never);
        m_MockPassphraseLimiter.Verify(x => x.ReleaseReservationAsync(It.IsAny<ulong>(), It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task GetAuthenticationAsync_Success_ReleasesReservation()
    {
        // Correct passphrases release so successes never consume failure quota.
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Returns(TestLToken);

        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        m_Service.NotifyAuthenticate(authResponse);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(result.IsSuccess, Is.True);
        m_MockPassphraseLimiter.Verify(x => x.ReleaseReservationAsync(TestUserId, It.IsAny<string>(), It.IsAny<System.Threading.CancellationToken>()), Times.Once);
    }

    #endregion

    #region NotifyAuthenticate Tests

    [Test]
    public async Task NotifyAuthenticate_BeforeModalSendCompletes_AcceptsOnlyFirstSubmission()
    {
        InitializeService(db => db.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken)));
        m_MockEncryptionService.Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase)).Returns(TestLToken);
        var sending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = new TaskCompletionSource<InteractionCallbackResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = CreateContext(() =>
        {
            sending.SetResult();
            return sent.Task;
        });
        var modal = CreateContext(() => Task.FromResult<InteractionCallbackResponse?>(null));

        var authTask = m_Service.GetAuthenticationAsync(new AuthenticationRequest(command, TestProfileId));
        await sending.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var guid = GetAuthenticationGuids(m_Service).Single();
        var first = new AuthenticationResponse(TestUserId, guid, TestPassphrase, modal);
        var duplicate = new AuthenticationResponse(TestUserId, guid, "duplicate", modal);
        var accepted = m_Service.NotifyAuthenticate(first);
        var acceptedDuplicate = m_Service.NotifyAuthenticate(duplicate);
        sent.SetResult(null);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Multiple(() =>
        {
            Assert.That(accepted, Is.True);
            Assert.That(acceptedDuplicate, Is.False);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
            Assert.That(m_Service.NotifyAuthenticate(first), Is.False);
            Assert.That(GetAuthenticationGuids(m_Service), Is.Empty);
        });
    }

    [Test]
    public async Task NotifyAuthenticate_AfterModalSendFails_RejectsLateSubmission()
    {
        InitializeService(db => db.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken)));
        string? guid = null;
        var command = CreateContext(() =>
        {
            guid = GetAuthenticationGuids(m_Service).Single();
            return Task.FromException<InteractionCallbackResponse?>(new InvalidOperationException("Modal send failed"));
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            m_Service.GetAuthenticationAsync(new AuthenticationRequest(command, TestProfileId)));

        Assert.That(guid, Is.Not.Null);
        Assert.That(m_Service.NotifyAuthenticate(new AuthenticationResponse(TestUserId, guid!, TestPassphrase, command)), Is.False);
        Assert.That(GetAuthenticationGuids(m_Service), Is.Empty);
    }

    [Test]
    public void NotifyAuthenticate_WithInvalidGuid_ReturnsFalse()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var authResponse = new AuthenticationResponse(
            TestUserId,
            "invalid-guid-12345",
            TestPassphrase,
            mockContext.Object);

        // Act
        var result = m_Service.NotifyAuthenticate(authResponse);

        // Assert
        Assert.That(result, Is.False);
    }

    [Test]
    [MaxTime(5000)]
    public async Task NotifyAuthenticate_WithValidGuid_ReturnsTrue()
    {
        // Arrange
        using var discordTestHelper = new DiscordTestHelper();
        var interaction = discordTestHelper.CreateModalInteraction(TestUserId);
        discordTestHelper.SetupRequestCapture();

        Mock<IInteractionContext> mockContext = new();
        mockContext.SetupGet(x => x.Interaction).Returns(interaction);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        _ = Task.Run(() => m_Service.GetAuthenticationAsync(request));

        while (discordTestHelper.CapturedRequests.Count == 0)
            await Task.Delay(50);

        var interactionResponse = await discordTestHelper.ExtractInteractionResponseDataAsync();
        var guid = Regex.Match(interactionResponse, "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}?").Value;

        var authResponse = new AuthenticationResponse(
            TestUserId,
            guid,
            TestPassphrase,
            mockContext.Object);

        // Act
        var result = m_Service.NotifyAuthenticate(authResponse);

        // Assert
        Assert.That(result, Is.True);
    }

    #endregion

    #region AuthenticationResult Tests

    [Test]
    public void AuthenticationResult_Success_CreatesValidResult()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var user = new UserDto { Id = TestUserId };

        // Act
        var result = AuthenticationResult.Success(
            TestUserId,
            TestLtUid,
            TestLToken,
            user,
            mockContext.Object);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Success));
            Assert.That(result.UserId, Is.EqualTo(TestUserId));
            Assert.That(result.LtUid, Is.EqualTo(TestLtUid));
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
            Assert.That(result.User, Is.EqualTo(user));
            Assert.That(result.Context, Is.EqualTo(mockContext.Object));
            Assert.That(result.ErrorMessage, Is.Null);
        });
    }

    [Test]
    public void AuthenticationResult_Failure_CreatesValidResult()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        const string errorMessage = "Test error message";

        // Act
        var result = AuthenticationResult.Failure(mockContext.Object, errorMessage);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Failure));
            Assert.That(result.ErrorMessage, Is.EqualTo(errorMessage));
            Assert.That(result.Context, Is.EqualTo(mockContext.Object));
            Assert.That(result.LToken, Is.Null);
            Assert.That(result.User, Is.Null);
        });
    }

    [Test]
    public void AuthenticationResult_Timeout_CreatesValidResult()
    {
        // Act
        var result = AuthenticationResult.Timeout();

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Timeout));
            Assert.That(result.ErrorMessage, Is.EqualTo("Authentication timed out"));
            Assert.That(result.Context, Is.Null);
            Assert.That(result.LToken, Is.Null);
            Assert.That(result.User, Is.Null);
        });
    }

    [Test]
    [MaxTime(15000)]
    public async Task GetAuthenticationAsync_WhenModalTimesOut_ClearsCurrentRequests()
    {
        // Arrange
        using var discordHelper = new DiscordTestHelper();
        discordHelper.SetupRequestCapture();

        var mockContext = new Mock<IInteractionContext>();
        var interaction = discordHelper.CreateModalInteraction(TestUserId);
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        var encryptedToken = "encrypted-token-for-timeout-test";

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, encryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        // Shorten timeout to avoid real 1-minute wait
        var prop = typeof(AuthenticationMiddlewareService)
            .GetProperty("TimeoutMinutes", BindingFlags.NonPublic | BindingFlags.Instance);
        prop?.SetValue(m_Service, 0.1f);

        // Act
        var authTask = m_Service.GetAuthenticationAsync(request);

        // Wait for the GUID to appear in m_CurrentRequests
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        // Wait for timeout
        var result = await authTask;

        // Assert - authentication should have timed out
        Assert.That(result.Status, Is.EqualTo(AuthStatus.Timeout));

        // Assert - late NotifyAuthenticate should be rejected (marker was cleaned up)
        var lateResponse = new AuthenticationResponse(TestUserId, guid, "some-passphrase", mockContext.Object);
        Assert.That(m_Service.NotifyAuthenticate(lateResponse), Is.False,
            "NotifyAuthenticate should return false for a GUID whose timeout has expired");

        Assert.That(GetAuthenticationGuids(m_Service), Is.Empty, "m_CurrentRequests should be empty after timeout cleanup");
    }

    #endregion

    #region AuthenticationRequest Tests

    [Test]
    public void AuthenticationRequest_Constructor_SetsProperties()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();

        // Act
        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(request.Context, Is.EqualTo(mockContext.Object));
            Assert.That(request.ProfileId, Is.EqualTo(TestProfileId));
        });
    }

    #endregion

    #region AuthenticationResponse Tests

    [Test]
    public void AuthenticationResponse_Constructor_SetsProperties()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        const string guid = "test-guid-123";

        // Act
        var response = new AuthenticationResponse(
            TestUserId,
            guid,
            TestPassphrase,
            mockContext.Object);

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(response.UserId, Is.EqualTo(TestUserId));
            Assert.That(response.Guid, Is.EqualTo(guid));
            Assert.That(response.Passphrase, Is.EqualTo(TestPassphrase));
            Assert.That(response.Context, Is.EqualTo(mockContext.Object));
        });
    }

    #endregion

    #region Legacy LToken Upgrade Tests

    [Test]
    public async Task GetAuthenticationAsync_LegacyFormatToken_ReEncryptsAndPersistsUpgrade()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        const string upgradedToken = "upgraded-token-base64";

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.IsLegacyFormat(TestEncryptedToken))
            .Returns(true);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Returns(TestLToken);

        m_MockEncryptionService
            .Setup(x => x.Encrypt(TestLToken, TestPassphrase))
            .Returns(upgradedToken);

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        var notifyResult = m_Service.NotifyAuthenticate(authResponse);

        // Act
        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert
        Assert.Multiple(() =>
        {
            Assert.That(notifyResult, Is.True);
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
        });

        m_MockEncryptionService.Verify(x => x.Encrypt(TestLToken, TestPassphrase), Times.Once);

        using var scope = m_DbFactory!.ScopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<UserDbContext>();
        var storedProfile = await db.UserProfiles.AsNoTracking()
            .SingleAsync(p => p.UserId == (long)TestUserId && p.ProfileId == TestProfileId);
        Assert.That(storedProfile.LToken, Is.EqualTo(upgradedToken));
    }

    [Test]
    public async Task GetAuthenticationAsync_LegacyUpgrade_DoesNotOverwriteConcurrentRotation()
    {
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData { Components = [] },
            User = new JsonUser { Id = TestUserId },
            Channel = new JsonChannel { Id = 987654321UL, Type = ChannelType.TextGuildChannel },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        InitializeService(context =>
        {
            context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
        });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.IsLegacyFormat(TestEncryptedToken))
            .Returns(true);
        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Callback(() =>
            {
                using var scope = m_DbFactory!.ScopeFactory.CreateScope();
                var rotationContext = scope.ServiceProvider.GetRequiredService<UserDbContext>();
                var profile = rotationContext.UserProfiles.Single(p => p.ProfileId == TestProfileId);
                profile.LToken = "rotated-during-login";
                profile.LastCheckIn = new DateTime(2026, 9, 7, 7, 8, 9, DateTimeKind.Utc);
                rotationContext.SaveChanges();
            })
            .Returns(TestLToken);
        m_MockEncryptionService
            .Setup(x => x.Encrypt(TestLToken, TestPassphrase))
            .Returns("stale-upgrade");

        var authTask = m_Service.GetAuthenticationAsync(new AuthenticationRequest(mockContext.Object, TestProfileId));
        var guid = await WaitForAuthenticationGuidAsync(m_Service);
        Assert.That(m_Service.NotifyAuthenticate(
            new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object)), Is.True);

        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        using var verificationScope = m_DbFactory!.ScopeFactory.CreateScope();
        var verificationContext = verificationScope.ServiceProvider.GetRequiredService<UserDbContext>();
        var storedProfile = await verificationContext.UserProfiles.AsNoTracking()
            .SingleAsync(p => p.ProfileId == TestProfileId);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Failure));
            Assert.That(storedProfile.LToken, Is.EqualTo("rotated-during-login"));
            Assert.That(storedProfile.LastCheckIn, Is.EqualTo(new DateTime(2026, 9, 7, 7, 8, 9, DateTimeKind.Utc)));
        });
    }

    [Test]
    public async Task GetAuthenticationAsync_LegacyUpgradePersistenceFails_AuthenticationStillSucceeds()
    {
        // Arrange
        var mockContext = new Mock<IInteractionContext>();
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData
            {
                Components = []
            },
            User = new JsonUser
            {
                Id = TestUserId
            },
            Channel = new JsonChannel
            {
                Id = 987654321UL,
                Type = ChannelType.TextGuildChannel
            },
            Entitlements = []
        }, null!, (_, _, _, _, _) => Task.FromResult<InteractionCallbackResponse?>(null), new RestClient());
        mockContext.SetupGet(x => x.Interaction).Returns(() => interaction);

        InitializeService(
            context =>
            {
                context.Users.Add(BuildUserModel(TestUserId, TestLtUid, TestEncryptedToken));
            },
            services =>
            {
                services.RemoveAll<UserDbContext>();
                services.AddScoped<UserDbContext>(sp => new ThrowingSaveChangesUserDbContext(
                    sp.GetRequiredService<DbContextOptions<UserDbContext>>()));
            });

        m_MockCacheService
            .Setup(x => x.GetAsync<BotUnlockTicket>(It.IsAny<string>()))
            .ReturnsAsync((BotUnlockTicket?)null);

        m_MockEncryptionService
            .Setup(x => x.IsLegacyFormat(TestEncryptedToken))
            .Returns(true);

        m_MockEncryptionService
            .Setup(x => x.Decrypt(TestEncryptedToken, TestPassphrase))
            .Returns(TestLToken);

        m_MockEncryptionService
            .Setup(x => x.Encrypt(TestLToken, TestPassphrase))
            .Returns("upgraded-token-base64");

        var request = new AuthenticationRequest(mockContext.Object, TestProfileId);
        var authTask = m_Service.GetAuthenticationAsync(request);
        var guid = await WaitForAuthenticationGuidAsync(m_Service);

        var authResponse = new AuthenticationResponse(TestUserId, guid, TestPassphrase, mockContext.Object);
        var notifyResult = m_Service.NotifyAuthenticate(authResponse);

        // Act
        var result = await authTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Assert - authentication result is unaffected by persistence failure
        Assert.Multiple(() =>
        {
            Assert.That(notifyResult, Is.True);
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(result.LToken, Is.EqualTo(TestLToken));
            Assert.That(result.Status, Is.EqualTo(AuthStatus.Success));
        });
    }

    private sealed class ThrowingSaveChangesUserDbContext(DbContextOptions<UserDbContext> options)
        : UserDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Simulated persistence failure");
        }
    }

    #endregion

    #region Helpers

    private void InitializeService(Action<UserDbContext>? seed = null,
        Action<IServiceCollection>? configureServices = null)
    {
        m_DbFactory?.Dispose();
        m_DbFactory = new TestDbContextFactory(seed: seed, configureServices: configureServices);
        m_Service = new AuthenticationMiddlewareService(
            m_MockCacheService.Object,
            m_MockEncryptionService.Object,
            m_DbFactory.ScopeFactory,
            m_MockLogger.Object,
            m_MockPassphraseLimiter.Object);
    }

    private static UserModel BuildUserModel(ulong userId, ulong ltUid, string ltoken, int profileId = TestProfileId)
    {
        var user = new UserModel
        {
            Id = (long)userId,
            Timestamp = DateTime.UtcNow
        };

        user.Profiles.Add(new UserProfileModel
        {
            User = user,
            UserId = user.Id,
            ProfileId = profileId,
            LtUid = (long)ltUid,
            LToken = ltoken
        });

        return user;
    }

    private static IInteractionContext CreateContext(Func<Task<InteractionCallbackResponse?>> sendResponse)
    {
        var interaction = new ModalInteraction(new JsonInteraction
        {
            Token = "sample_token",
            Data = new JsonInteractionData { Components = [] },
            User = new JsonUser { Id = TestUserId },
            Channel = new JsonChannel { Id = 987654321UL, Type = ChannelType.TextGuildChannel },
            Entitlements = []
        }, null!, (_, _, _, _, _) => sendResponse(), new RestClient());
        var context = new Mock<IInteractionContext>();
        context.SetupGet(x => x.Interaction).Returns(interaction);
        return context.Object;
    }

    private static IEnumerable<string> GetAuthenticationGuids(AuthenticationMiddlewareService service)
    {
        var field = typeof(AuthenticationMiddlewareService)
            .GetField("m_CurrentRequests", BindingFlags.Instance | BindingFlags.NonPublic);
        if (field?.GetValue(service) is not IDictionary requests)
            throw new InvalidOperationException("Unable to access m_CurrentRequests");

        return requests.Keys.Cast<string>();
    }

    private static async Task<string> WaitForAuthenticationGuidAsync(AuthenticationMiddlewareService service,
        TimeSpan timeout = default)
    {
        var sw = Stopwatch.StartNew();
        var cutoff = timeout == default ? TimeSpan.FromSeconds(5) : timeout;

        while (sw.Elapsed < cutoff)
        {
            if (GetAuthenticationGuids(service).FirstOrDefault() is { } guid)
                return guid;

            await Task.Delay(25);
        }

        throw new TimeoutException("Authentication request was not registered in time.");
    }

    #endregion
}


