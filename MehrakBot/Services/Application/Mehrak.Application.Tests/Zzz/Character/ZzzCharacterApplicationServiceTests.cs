#region

using System.Text.Json;
using System.Text.Json.Nodes;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services;
using Mehrak.Application.Tests.TestUtils;
using Mehrak.Application.Zzz;
using Mehrak.Application.Zzz.Character;
using Mehrak.Domain.Cache;
using Mehrak.Domain.Card;
using Mehrak.Domain.Character;
using Mehrak.Domain.Character.Models;
using Mehrak.Domain.Command.Models;
using Mehrak.Domain.Image;
using Mehrak.Domain.Image.Abstractions;
using Mehrak.Domain.Shared.Enums;
using Mehrak.Domain.Shared.Models;
using Mehrak.Domain.Shared.Services;
using Mehrak.Domain.User.Abstractions;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.GameRole;
using Mehrak.GameApi.Shared;
using Mehrak.GameApi.Shared.Types;
using Mehrak.GameApi.Wiki;
using Mehrak.GameApi.Zzz;
using Mehrak.GameApi.Zzz.Types;
using Mehrak.Infrastructure.User;
using Mehrak.Infrastructure.User.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

#endregion

namespace Mehrak.Application.Tests.Zzz.Character;

[Parallelizable(ParallelScope.Self)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public class ZzzCharacterApplicationServiceTests
{
    private static readonly ZzzMetadataProvider Metadata = new();
    private TestDbContextFactory m_DbFactory = null!;
    private Mock<IPortraitMatcher> m_PortraitMatcherMock = null!;
    private Mock<IImageFetcher> m_ImageFetcherMock = null!;
    private Mock<IUserPortraitService> m_UserPortraitServiceMock = null!;

    private static string TestDataPath => Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz");

    [SetUp]
    public void Setup()
    {
        m_DbFactory = new TestDbContextFactory();
    }

    [TearDown]
    public void TearDown()
    {
        m_DbFactory.Dispose();
    }

    #region Unit Tests

    [Test]
    public async Task ExecuteAsync_InvalidLogin_ReturnsAuthError()
    {
        // Arrange
        var (service, _, _, _, _, _, gameRoleApiMock, _, _, _, _, _, _, _) = SetupMocks();
        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Failure(StatusCode.Unauthorized, "Invalid credentials"));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.AuthError));
            Assert.That(result.Error!.Code, Is.EqualTo(CommandErrorCode.AuthenticationRequired));
        }
    }

    [Test]
    public async Task ExecuteAsync_CharacterListApiError_ReturnsApiError()
    {
        // Arrange
        var (service, characterApiMock, _, _, _, _, gameRoleApiMock, _, _, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Failure(StatusCode.ExternalServerError,
                "API Error"));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
            Assert.That(result.Error!.Target, Is.EqualTo(CommandErrorTarget.CharacterList));
        }
    }

    [Test]
    public async Task ExecuteAsync_UpdatesCharacterCache_WhenCharacterListFetched()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, _, _, gameRoleApiMock, _, _, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        // Assert
        characterCacheMock.Verify(x => x.UpsertCharacters(
                Game.ZenlessZoneZero,
                It.Is<IEnumerable<CharacterUpsertEntry>>(entries => entries.Any(e => e.Name == "Jane" && e.ServerId == 1))),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_CharacterNotFound_ReturnsNotFoundMessage()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, _, _, gameRoleApiMock, _, _, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var context = CreateContext(1, 1ul, "test", ("character", "NonExistentCharacter"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(((CharacterCardsOutcome)result.Outcome!).State, Is.EqualTo(OperationOutcome.Empty));
            Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.All(x => x.Status == CharacterCardStatus.NotFound), Is.True);
        }

        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_CharacterFoundByAlias_ReturnsSuccess()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, aliasServiceMock, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock,
            _, cardServiceMock, _, attachmentStorageMock, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        // Setup alias mapping
        var aliases = new Dictionary<string, string> { { "JD", "Jane" } };
        aliasServiceMock.Setup(x => x.GetAliases(Game.ZenlessZoneZero))
            .Returns(aliases);

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>())).ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "JD"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).Any(), Is.True);
        }

        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WikiApiError_ReturnsApiError()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, _, gameRoleApiMock, wikiApiMock, _, _, _, _, _, _) =
            SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(false);

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Failure(StatusCode.ExternalServerError, "Wiki API Error"));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
            Assert.That(result.Error!.Target, Is.EqualTo(CommandErrorTarget.CharacterImage));
        }

        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_ImageUpdateFails_ReturnsBotError()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, _, _, _, _, _, _, _) =
            SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        // Make image update fail
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(false);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
            Assert.That(result.Error!.Code, Is.EqualTo(CommandErrorCode.ImageUpdateFailed));
        }

        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WhenAttachmentAlreadyExists_TracksCharacterSelectionMetrics()
    {
        // Arrange
        var (service, characterApiMock, _, _, _, _, gameRoleApiMock, _, cardServiceMock, metricsMock,
            attachmentStorageMock, _, _, _) = SetupMocks();

        gameRoleApiMock
            .Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock
            .Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock
            .Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        attachmentStorageMock
            .Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).Any(), Is.True);

        metricsMock.Verify(x => x.TrackCharacterSelection(nameof(Game.ZenlessZoneZero), "jane"), Times.Once);
        cardServiceMock.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()), Times.Never);
        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    [TestCase("Jane_TestData.json", "Jane")]
    public async Task ExecuteAsync_ValidRequest_ReturnsSuccessWithCard(string testDataFile, string characterName)
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, _,
            cardServiceMock, metricsMock, attachmentStorageMock, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync(testDataFile);
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", characterName), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Length, Is.GreaterThan(0));
            Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).Any(), Is.True);
        }

        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);

        metricsMock.Verify(
            x => x.TrackCharacterSelection(nameof(Game.ZenlessZoneZero), characterName.ToLowerInvariant()),
            Times.Once);

        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_StoresGameUid_WhenNotPreviouslyStored()
    {
        // Arrange
        var (service, characterApiMock, _, _, _, _, gameRoleApiMock, _, _, _, _, userContext, _, _) = SetupMocks();

        var profile = CreateTestProfile();
        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(profile));

        SeedUserProfile(userContext, 1ul, 1, 1ul);

        // Force early exit after UpdateGameUid by making char API fail
        characterApiMock
            .Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Failure(StatusCode.ExternalServerError, "err"));

        var context = CreateContext(1, 1ul, "test", ("character", "any"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        var stored = await userContext.GameUids.SingleOrDefaultAsync();
        Assert.That(stored, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.GameUid, Is.EqualTo(profile.GameUid));
            Assert.That(stored.Region, Is.EqualTo(Server.Asia.ToString()));
            Assert.That(stored.Game, Is.EqualTo(Game.ZenlessZoneZero));
        }
    }

    [Test]
    public async Task ExecuteAsync_DoesNotStoreGameUid_WhenAlreadyStored()
    {
        // Arrange
        var (service, characterApiMock, _, _, _, _, gameRoleApiMock, _, _, _, _, userContext, _, _) = SetupMocks();

        var profile = CreateTestProfile();
        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(profile));

        var seededProfile = SeedUserProfile(userContext, 1ul, 1, 1ul);
        userContext.GameUids.Add(new ProfileGameUid
        {
            ProfileId = seededProfile.Id,
            Game = Game.ZenlessZoneZero,
            Region = Server.Asia.ToString(),
            GameUid = profile.GameUid
        });
        await userContext.SaveChangesAsync();

        characterApiMock
            .Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Failure(StatusCode.ExternalServerError, "err"));

        var context = CreateContext(1, 1ul, "test", ("character", "any"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        Assert.That(await userContext.GameUids.CountAsync(), Is.EqualTo(1));
        Assert.That((await userContext.GameUids.SingleAsync()).GameUid, Is.EqualTo(profile.GameUid));
    }

    [Test]
    public async Task ExecuteAsync_DoesNotStoreGameUid_WhenUserOrProfileMissing()
    {
        // Arrange
        var (service, characterApiMock, _, _, _, _, gameRoleApiMock, _, _, _, _, userContext, _, _) = SetupMocks();

        var profile = CreateTestProfile();
        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(profile));

        characterApiMock
            .Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Failure(StatusCode.ExternalServerError, "err"));

        var context = CreateContext(1, 1ul, "test", ("character", "any"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);
        Assert.That(await userContext.GameUids.AnyAsync(), Is.False);

        SeedUserProfile(userContext, 1ul, 2, 99999ul);

        await service.ExecuteAsync(context);
        Assert.That(await userContext.GameUids.AnyAsync(), Is.False);
    }

    [Test]
    public async Task ExecuteAsync_WikiFallback_WhenInitialLocaleFails_UsesAlternateLocale()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        var charImageName = fullCharData.AvatarList[0].ToImageName();

        imageRepositoryMock
            .Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .Returns((string file, CancellationToken _) => Task.FromResult(file != charImageName));

        imageUpdaterMock
            .Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock
            .Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        const string expectedUrl = "https://example.com/zzz_char.png";
        var wikiSuccessNode = JsonNode.Parse("""
        {
          "data": {
            "page": {
              "modules": [
                {
                  "components": [
                    {
                      "component_id": "gallery_character",
                      "data": "{\"list\":[{\"img\":\"https://example.com/zzz_char.png\",\"tag_list\":[],\"id\":\"1000000001\"}]}\n"
                    }
                  ]
                }
              ]
            }
          }
        }
        """)!;

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Failure(StatusCode.ExternalServerError, "Not found"));
        wikiApiMock.Setup(x => x.GetAsync(It.Is<WikiApiContext>(c => c.Locale == WikiLocales.CN), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(wikiSuccessNode));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.True);
        }

        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        wikiApiMock.Verify(x => x.GetAsync(It.Is<WikiApiContext>(ctx => ctx.Locale == WikiLocales.CN), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(It.Is<IImageData>(x => x.Url == expectedUrl), It.IsAny<IImageProcessor>()));
    }

    [Test]
    public async Task ExecuteAsync_WithEquippedOutfit_MatchesGalleryEntryAndUpdatesOutfitPortrait()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        const string basePortraitName = "zzz/portrait_1261.png";
        const string outfitPortraitName = "zzz/portrait_1261_8888.png";

        imageRepositoryMock
            .Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) =>
                Task.FromResult(file != basePortraitName && file != outfitPortraitName));

        imageUpdaterMock
            .Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        portraitConfigMock
            .Setup(x => x.GetConfigAsync(Game.ZenlessZoneZero, It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((Game _, int _, int subId) => new CharacterPortraitConfig { OffsetX = subId });

        ICardGenerationContext<ZzzFullAvatarData>? capturedContext = null;
        var cardStream = new MemoryStream();
        cardServiceMock
            .Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .Callback<ICardGenerationContext<ZzzFullAvatarData>, CancellationToken>((ctx, _) => capturedContext = ctx)
            .ReturnsAsync(cardStream);

        var wikiSuccessNode = JsonNode.Parse("""
        {
          "data": {
            "page": {
              "modules": [
                {
                  "components": [
                    {
                      "component_id": "gallery_character",
                      "data": "{\"list\":[{\"img\":\"https://example.com/base.png\",\"tag_list\":[],\"id\":\"1000000001\"},{\"img\":\"https://example.com/skin_a.png\",\"tag_list\":[],\"id\":\"1000000002\"},{\"img\":\"https://example.com/skin_b.jpg\",\"tag_list\":[],\"id\":\"1000000003\"},{\"img\":\"https://example.com/skin_c.png\",\"tag_list\":[],\"id\":\"1000000004\"}]}\n"
                    }
                  ]
                }
              ]
            }
          }
        }
        """)!;

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(wikiSuccessNode));

        m_ImageFetcherMock.Setup(x => x.FetchBytesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                url.Contains("skin_a") ? CreatePortraitBytes(1) : url.Contains("skin_c") ? CreatePortraitBytes(3) :
                url.EndsWith("base.png") || url.Contains("role_vertical_painting") ? CreatePortraitBytes(4) : CreatePortraitBytes(2));

        m_PortraitMatcherMock
            .Setup(x => x.MatchAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] reference, byte[] candidate, CancellationToken _) =>
                ((reference[^1] == 4 && candidate[^1] == 4) || (reference[^1] == 2 && candidate[^1] == 3), 0.9f));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.True);

        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Name == basePortraitName && d.Url == "https://example.com/base.png"),
            It.IsAny<IImageProcessor>()), Times.Once);

        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Name == outfitPortraitName && d.Url == "https://example.com/skin_c.png"),
            It.IsAny<IImageProcessor>()), Times.Once);

        Assert.That(capturedContext!.PortraitConfig!.OffsetX, Is.EqualTo(8888));
        portraitConfigMock.Verify(
            x => x.GetConfigAsync(Game.ZenlessZoneZero, 1261, 8888), Times.Once);
        attachmentStorageMock.Verify(
            x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        // The base portrait and the two PNG outfit candidates are matched; JPEG is filtered.
        m_PortraitMatcherMock.Verify(
            x => x.MatchAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()),
            Times.Exactly(4));
    }

    [Test]
    public async Task ExecuteAsync_WithActivePortraitAndNewOutfit_UsesCustomPortraitCacheKey()
    {
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, attachmentStorageMock, _, _, _) = SetupMocks();

        var profile = CreateTestProfile();
        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(profile));
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        const string basePortraitName = "zzz/portrait_1261.png";
        const string outfitPortraitName = "zzz/portrait_1261_8888.png";
        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) =>
                Task.FromResult(file != basePortraitName && file != outfitPortraitName));
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var uploadId = Guid.NewGuid();
        const string portraitKey = "portraits/custom.png";
        var portraitConfig = new UserPortraitConfigDto { OffsetX = 7 };
        m_UserPortraitServiceMock.Setup(x => x.GetUserPortraitsAsync(
                1, Game.ZenlessZoneZero, "Jane", It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new UserPortraitUploadDto
                {
                    Id = uploadId,
                    S3Key = portraitKey,
                    IsActive = true,
                    Config = portraitConfig
                }
            ]);
        m_UserPortraitServiceMock.Setup(x => x.GetPortraitImageAsync(
                1, portraitKey, uploadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AttachmentDownloadResult(new MemoryStream([1]), "image/png"));

        var fileNames = new List<string>();
        attachmentStorageMock.Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, CancellationToken>((name, _) => fileNames.Add(name))
            .ReturnsAsync(false);

        ICardGenerationContext<ZzzFullAvatarData>? capturedContext = null;
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .Callback<ICardGenerationContext<ZzzFullAvatarData>, CancellationToken>((ctx, _) => capturedContext = ctx)
            .ReturnsAsync(new MemoryStream());

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(CreateWikiGalleryNode(
                "https://example.com/base.png", "https://example.com/outfit.png")));
        m_ImageFetcherMock.Setup(x => x.FetchBytesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                CreatePortraitBytes((byte)(url.Contains("outfit.png") || url.Contains("role_square_avatar") ? 2 : 1)));
        m_PortraitMatcherMock.Setup(x => x.MatchAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] reference, byte[] candidate, CancellationToken _) => (reference[^1] == candidate[^1], 1f));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        var result = await service.ExecuteAsync(context);

        var activePortrait = new ActivePortrait(portraitKey, uploadId, portraitConfig);
        var expectedCustomName = AttachmentNameBuilder.BuildName("zzz", "character", $"v2:{Metadata.Fingerprint}", fullCharData, profile,
            new
            {
                Server = Server.Asia,
                Portrait = activePortrait,
                StockConfig = (CharacterPortraitConfig?)null,
                PortraitSubId = 8888
            });
        var stockName = AttachmentNameBuilder.BuildName("zzz", "character", $"v2:{Metadata.Fingerprint}", fullCharData, profile,
            new
            {
                Server = Server.Asia,
                Portrait = (ActivePortrait?)null,
                StockConfig = (CharacterPortraitConfig?)null,
                PortraitSubId = 8888
            });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(fileNames, Has.Count.EqualTo(2));
            Assert.That(fileNames[1], Is.EqualTo(expectedCustomName));
            Assert.That(fileNames[1], Is.Not.EqualTo(stockName));
            Assert.That(capturedContext!.PortraitImageStream, Is.Not.Null);
            Assert.That(capturedContext.PortraitConfig!.OffsetX, Is.EqualTo(7));
        }
    }

    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(true, false)]
    public async Task ExecuteAsync_ActiveCustomPortraitWithoutStock_OnlyRequiresSuccessfulCustomDownload(
        bool wikiFails, bool customDownloadSucceeds)
    {
        var (service, characterApi, _, _, imageRepository, imageUpdater, gameRoleApi, wikiApi,
            cardService, _, _, _, _, _) = SetupMocks();
        gameRoleApi.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));
        characterApi.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));
        var data = await LoadTestDataAsync("Jane_TestData.json");
        if (!wikiFails) data.AvatarWiki.Clear();
        characterApi.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(data));
        imageRepository.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) => Task.FromResult(file != "zzz/portrait_1261.png"));
        imageUpdater.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        wikiApi.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Failure(StatusCode.Timeout, "Wiki unavailable"));
        var uploadId = Guid.NewGuid();
        m_UserPortraitServiceMock.Setup(x => x.GetUserPortraitsAsync(1, Game.ZenlessZoneZero, "Jane", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UserPortraitUploadDto
            {
                Id = uploadId, S3Key = "portraits/custom.png", IsActive = true, Config = new UserPortraitConfigDto()
            }]);
        m_UserPortraitServiceMock.Setup(x => x.GetPortraitImageAsync(1, "portraits/custom.png", uploadId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(customDownloadSucceeds ? new AttachmentDownloadResult(new MemoryStream([1]), "image/png") : null);
        cardService.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryStream());

        var result = await service.ExecuteAsync(CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString())));

        Assert.That(result.IsSuccess, Is.EqualTo(customDownloadSucceeds), result.Error?.ToString());
        cardService.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>(), It.IsAny<CancellationToken>()),
            customDownloadSucceeds ? Times.Once() : Times.Never());
    }

    [Test]
    public async Task ExecuteAsync_WithEquippedOutfit_NoMatchingGalleryEntry_SkipsOutfitPortrait()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock
            .Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) => Task.FromResult(file == "zzz/portrait_1261.png"));

        imageUpdaterMock
            .Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock
            .Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var wikiSuccessNode = JsonNode.Parse("""
        {
          "data": {
            "page": {
              "modules": [
                {
                  "components": [
                    {
                      "component_id": "gallery_character",
                      "data": "{\"list\":[{\"img\":\"https://example.com/base.png\",\"tag_list\":[],\"id\":\"1000000001\"},{\"img\":\"https://example.com/skin_a.png\",\"tag_list\":[],\"id\":\"1000000002\"}]}\n"
                    }
                  ]
                }
              ]
            }
          }
        }
        """)!;

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(wikiSuccessNode));

        m_ImageFetcherMock.Setup(x => x.FetchBytesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePortraitBytes(1));

        m_PortraitMatcherMock
            .Setup(x => x.MatchAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((false, 0.1f));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert - outfit portrait is never updated; the card still renders with the base portrait
        Assert.That(result.IsSuccess, Is.True);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Name == "zzz/portrait_1261_8888.png"),
            It.IsAny<IImageProcessor>()), Times.Never);
        portraitConfigMock.Verify(x => x.GetConfigAsync(Game.ZenlessZoneZero, 1261, 0), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WhenOutfitGalleryFails_UsesExistingBasePortrait()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        const string basePortraitName = "zzz/portrait_1261.png";
        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) => Task.FromResult(file == basePortraitName));
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(new MemoryStream());

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Failure(StatusCode.Timeout, "Wiki unavailable"));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.True);
        cardServiceMock.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()), Times.Once);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Name == "zzz/portrait_1261_8888.png"),
            It.IsAny<IImageProcessor>()), Times.Never);
    }

    [Test]
    public async Task ExecuteAsync_WhenOutfitPortraitUpdateFails_UsesExistingBasePortrait()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        const string outfitPortraitName = "zzz/portrait_1261_8888.png";
        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string file, CancellationToken _) => Task.FromResult(file != outfitPortraitName));
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(
                It.IsAny<IImageData>(), It.IsAny<IImageProcessor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(
                It.Is<IImageData>(data => data.Name == outfitPortraitName),
                It.IsAny<IImageProcessor>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("outfit CDN unavailable"));
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(new MemoryStream());

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(CreateWikiGalleryNode(
                "https://example.com/base.png", "https://example.com/outfit.png")));
        m_ImageFetcherMock.Setup(x => x.FetchBytesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string url, CancellationToken _) =>
                CreatePortraitBytes((byte)(url.Contains("outfit.png") || url.Contains("role_square_avatar") ? 2 : 1)));
        m_PortraitMatcherMock.Setup(x => x.MatchAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] reference, byte[] candidate, CancellationToken _) => (reference[^1] == candidate[^1], 1f));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.True);
        cardServiceMock.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()), Times.Once);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Name == outfitPortraitName), It.IsAny<IImageProcessor>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_WhenBasePortraitUpdateFailsWithoutFallback_ReturnsImageUpdateError()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        const string basePortraitName = "zzz/portrait_1261.png";
        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(
                It.IsAny<IImageData>(), It.IsAny<IImageProcessor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(
                It.Is<IImageData>(data => data.Name == basePortraitName),
                It.IsAny<IImageProcessor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(new MemoryStream());

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(CreateWikiGalleryNode("https://example.com/base.png")));

        m_ImageFetcherMock.Setup(x => x.FetchBytesAsync(fullCharData.AvatarList[0].RoleSquareUrl, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePortraitBytes(2));
        m_PortraitMatcherMock.Setup(x => x.MatchAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[] reference, byte[] _, CancellationToken _) => (reference[^1] == 1, 1f));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.False);
        Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
        Assert.That(result.Error!.Code, Is.EqualTo(CommandErrorCode.ImageUpdateFailed));
        cardServiceMock.Verify(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()), Times.Never);
    }

    [Test]
    public async Task ExecuteAsync_WhenCnBaseGalleryEntryIsInvalid_UsesAlternateLocale()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, _, _, _, _, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(CreateBasicCharacterList()));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(new MemoryStream());

        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Failure(StatusCode.ExternalServerError, "Not found"));
        wikiApiMock.Setup(x => x.GetAsync(
                It.Is<WikiApiContext>(x => x.Locale == WikiLocales.CN), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(CreateWikiGalleryNode(string.Empty)));
        wikiApiMock.Setup(x => x.GetAsync(
                It.Is<WikiApiContext>(x => x.Locale == WikiLocales.EN), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(CreateWikiGalleryNode("https://example.com/en_base.png")));

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        Assert.That(result.IsSuccess, Is.True);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(d => d.Url == "https://example.com/en_base.png"),
            It.IsAny<IImageProcessor>()), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_FetchesPortraitConfigForCharacter()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, _,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        portraitConfigMock.Setup(x => x.GetConfigAsync(It.IsAny<Game>(), It.IsAny<int>()))
            .ReturnsAsync((CharacterPortraitConfig?)null);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        // Assert
        var expectedId = fullCharData.AvatarList.First(x => x.Name == "Jane").Id;
        portraitConfigMock.Verify(x => x.GetConfigAsync(Game.ZenlessZoneZero, expectedId), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_PassesPortraitConfigToCardContext()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, _,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var portraitConfig = new CharacterPortraitConfig { OffsetX = 5, OffsetY = 10 };
        var expectedId = fullCharData.AvatarList.First(x => x.Name == "Jane").Id;
        portraitConfigMock.Setup(x => x.GetConfigAsync(Game.ZenlessZoneZero, expectedId))
            .ReturnsAsync(portraitConfig);

        ICardGenerationContext<ZzzFullAvatarData>? capturedContext = null;
        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .Callback<ICardGenerationContext<ZzzFullAvatarData>, CancellationToken>((ctx, _) => capturedContext = ctx)
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        // Assert
        Assert.That(capturedContext, Is.Not.Null);
        Assert.That(capturedContext!.PortraitConfig, Is.Not.Null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(capturedContext.PortraitConfig!.OffsetX, Is.EqualTo(5));
            Assert.That(capturedContext.PortraitConfig.OffsetY, Is.EqualTo(10));
        }
    }

    [Test]
    public async Task ExecuteAsync_WithEquippedOutfit_FetchesOutfitKeyedPortraitConfig()
    {
        // Arrange
        var (service, characterApiMock, _, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, _,
            cardServiceMock, _, attachmentStorageMock, _, portraitConfigMock, _) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarList[0].RoleSquareUrl =
            "https://act-webstatic.hoyoverse.com/game_record/zzzv2/role_square_avatar/role_square_avatar_1261_8888.png";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(true);

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        portraitConfigMock.Setup(x => x.GetConfigAsync(It.IsAny<Game>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((CharacterPortraitConfig?)null);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        await service.ExecuteAsync(context);

        // Assert
        var expectedId = fullCharData.AvatarList.First(x => x.Name == "Jane").Id;
        portraitConfigMock.Verify(x => x.GetConfigAsync(Game.ZenlessZoneZero, expectedId, 8888), Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_AggregateWikiUrl_ResolvesEntryPageAndPassesToWiki()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, metricsMock, attachmentStorageMock, _, portraitConfigMock, entryPageApiMock) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarWiki["1261"] = "https://wiki.hoyolab.com/pc/zzz/aggregate/8";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(false);

        var entryPageList = new ZzzCharacterEntryPageList
        {
            List =
            [
                new ZzzCharacterEntryPageData { Name = "Jane Doe", EntryPageId = "1072" }
            ]
        };
        entryPageApiMock.Setup(x => x.GetAsync(It.IsAny<ZzzCharacterEntryPageApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<ZzzCharacterEntryPageList>.Success(entryPageList));

        const string expectedImageUrl = "https://example.com/zzz_char.png";
        var wikiSuccessNode = JsonNode.Parse("""
        {
          "data": {
            "page": {
              "modules": [
                {
                  "components": [
                    {
                      "component_id": "gallery_character",
                      "data": "{\"list\":[{\"img\":\"https://example.com/zzz_char.png\",\"tag_list\":[],\"id\":\"1000000001\"}]}\n"
                    }
                  ]
                }
              ]
            }
          }
        }
        """)!;
        wikiApiMock.Setup(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<JsonNode>.Success(wikiSuccessNode));

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.True);
            Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).Any(), Is.True);
        }

        entryPageApiMock.Verify(x => x.GetAsync(
            It.Is<ZzzCharacterEntryPageApiContext>(c => c.UserId == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        wikiApiMock.Verify(x => x.GetAsync(
            It.Is<WikiApiContext>(c => c.EntryPage == "1072"),
            It.IsAny<CancellationToken>()), Times.Once);
        imageUpdaterMock.Verify(x => x.UpdateImageAsync(
            It.Is<IImageData>(img => img.Url == expectedImageUrl),
            It.IsAny<IImageProcessor>()), Times.AtLeastOnce);
        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);
        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_AggregateWikiUrl_ApiFailure_WithoutPortrait_ReturnsImageError()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, metricsMock, attachmentStorageMock, _, portraitConfigMock, entryPageApiMock) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarWiki["1261"] = "https://wiki.hoyolab.com/pc/zzz/aggregate/8";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(false);

        entryPageApiMock.Setup(x => x.GetAsync(It.IsAny<ZzzCharacterEntryPageApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<ZzzCharacterEntryPageList>.Failure(StatusCode.ExternalServerError, "API error"));

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
        }

        entryPageApiMock.Verify(x => x.GetAsync(
            It.Is<ZzzCharacterEntryPageApiContext>(c => c.UserId == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        wikiApiMock.Verify(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()), Times.Never);
        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    public async Task ExecuteAsync_AggregateWikiUrl_CharacterNotFound_WithoutPortrait_ReturnsImageError()
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock, wikiApiMock,
            cardServiceMock, metricsMock, attachmentStorageMock, _, portraitConfigMock, entryPageApiMock) = SetupMocks();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync("Jane_TestData.json");
        fullCharData.AvatarWiki["1261"] = "https://wiki.hoyolab.com/pc/zzz/aggregate/8";
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>()))
            .ReturnsAsync(false);

        var entryPageList = new ZzzCharacterEntryPageList
        {
            List =
            [
                new ZzzCharacterEntryPageData { Name = "Some Other Character", EntryPageId = "9999" }
            ]
        };
        entryPageApiMock.Setup(x => x.GetAsync(It.IsAny<ZzzCharacterEntryPageApiContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Result<ZzzCharacterEntryPageList>.Success(entryPageList));

        imageUpdaterMock.Setup(x => x.UpdateImageAsync(It.IsAny<IImageData>(), It.IsAny<IImageProcessor>()))
            .ReturnsAsync(true);

        var cardStream = new MemoryStream();
        cardServiceMock.Setup(x => x.GetCardAsync(It.IsAny<ICardGenerationContext<ZzzFullAvatarData>>()))
            .ReturnsAsync(cardStream);

        var context = CreateContext(1, 1ul, "test", ("character", "Jane"), ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        // Assert
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.FailureReason, Is.EqualTo(CommandFailureReason.ApiError));
        }

        entryPageApiMock.Verify(x => x.GetAsync(
            It.Is<ZzzCharacterEntryPageApiContext>(c => c.UserId == 1),
            It.IsAny<CancellationToken>()), Times.Once);
        wikiApiMock.Verify(x => x.GetAsync(It.IsAny<WikiApiContext>(), It.IsAny<CancellationToken>()), Times.Never);
        attachmentStorageMock.Verify(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Never);
        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    #endregion

    #region Integration Tests

    [Test]
    [TestCase("Jane_TestData.json", "Jane")]
    [TestCase("Miyabi_TestData.json", "Miyabi")]
    public async Task IntegrationTest_WithRealCardService_GeneratesCard(string testDataFile, string characterName)
    {
        // Arrange
        var (service, characterApiMock, characterCacheMock, _, gameRoleApiMock, attachmentStorageMock, _, _) = SetupIntegrationTest();

        gameRoleApiMock.Setup(x => x.GetAsync(It.IsAny<GameRoleApiContext>()))
            .ReturnsAsync(Result<GameProfileDto>.Success(CreateTestProfile()));

        var charList = CreateBasicCharacterList();
        characterApiMock.Setup(x => x.GetAllCharactersAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<IEnumerable<ZzzBasicAvatarData>>.Success(charList));

        var fullCharData = await LoadTestDataAsync(testDataFile);
        characterApiMock.Setup(x => x.GetCharacterDetailAsync(It.IsAny<CharacterApiContext>()))
            .ReturnsAsync(Result<ZzzFullAvatarData>.Success(fullCharData));

        var context = CreateContext(S3TestHelper.Instance.GetUniqueUserId(), 1ul, "test",
            ("character", characterName),
            ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        using (Assert.EnterMultipleScope())
        {
            // Assert
            Assert.That(result.IsSuccess, Is.True, $"Expected success but got: {result.Error?.Message}");
            Assert.That(result.Outcome, Is.Not.Null);
        }
        Assert.That(((CharacterCardsOutcome)result.Outcome!).Items.Length, Is.GreaterThan(0));

        var attachment = ((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).FirstOrDefault();
        Assert.That(attachment, Is.Not.Null, "Expected an attachment component");
        Assert.That(!string.IsNullOrWhiteSpace(attachment!.StorageFileName));

        attachmentStorageMock.Verify(x => x.StoreAsync(It.Is<string>(n => n == attachment.StorageFileName), It.IsAny<Stream>(), It.IsAny<CancellationToken>()), Times.Once);

        characterCacheMock.Verify(x => x.UpsertCharacters(Game.ZenlessZoneZero, It.IsAny<IEnumerable<CharacterUpsertEntry>>()),
            Times.Once);
    }

    [Test]
    [Explicit("This test calls real API - only run manually")]
    public async Task IntegrationTest_WithRealApi_FullFlow()
    {
        // This test requires real credentials and should only be run manually
        // It demonstrates the full integration with the actual HoYoLab API

        var config = new ConfigurationBuilder().AddJsonFile("appsettings.test.json").Build()
            .GetRequiredSection("Credentials");

        var testLtUid = ulong.Parse(config["LtUid"] ?? "0");
        var testLToken = config["LToken"];
        var characterName = "Jane"; // Replace with a character you own

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testLtUid, Is.GreaterThan(0), "LtUid must be set in appsettings.test.json");
            Assert.That(testLToken, Is.Not.Null.And.Not.Empty, "LToken must be set in appsettings.test.json");
        }

        var (service, _, storedAttachments, _) = SetupRealApiIntegrationTest();

        var context = CreateContext(S3TestHelper.Instance.GetUniqueUserId(), testLtUid, testLToken!,
            ("character", characterName),
            ("server", Server.Asia.ToString()));

        // Act
        var result = await service.ExecuteAsync(context);

        Assert.That(result.IsSuccess, Is.True, $"API call failed: {result.Error?.Message}");

        if (result.IsSuccess)
        {
            var attachment = ((CharacterCardsOutcome)result.Outcome!).Items.Where(x => x.Image != null).Select(x => x.Image!).FirstOrDefault();
            Assert.That(attachment, Is.Not.Null, "Expected an attachment component");
            Assert.That(storedAttachments.TryGetValue(attachment!.StorageFileName, out var storedStream), Is.True);
            Assert.That(storedStream!.Length, Is.GreaterThan(0));

            // Save output
            var outputDirectory = Path.Combine(AppContext.BaseDirectory, "Output", "RealApi");
            Directory.CreateDirectory(outputDirectory);
            var outputImagePath = Path.Combine(outputDirectory, $"ZzzCharacterRealApi_{characterName}.jpg");

            storedStream.Position = 0;
            await using var fileStream = File.Create(outputImagePath);
            await storedStream.CopyToAsync(fileStream);
        }
    }

    #endregion

    #region Helper Methods

    private (
        ZzzCharacterApplicationService Service,
        Mock<ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext>> CharacterApiMock,
        Mock<ICharacterCacheService> CharacterCacheMock,
        Mock<IAliasService> AliasServiceMock,
        Mock<IImageRepository> ImageRepositoryMock,
        Mock<IImageUpdaterService> ImageUpdaterMock,
        Mock<IApiService<GameProfileDto, GameRoleApiContext>> GameRoleApiMock,
        Mock<IApiService<JsonNode, WikiApiContext>> WikiApiMock,
        Mock<ICardService<ZzzFullAvatarData>> CardServiceMock,
        Mock<IApplicationMetrics> MetricsMock,
        Mock<IAttachmentStorageService> AttachmentStorageMock,
        UserDbContext UserContext,
        Mock<ICharacterPortraitConfigService> PortraitConfigMock,
        Mock<IApiService<ZzzCharacterEntryPageList, ZzzCharacterEntryPageApiContext>> EntryPageApiMock
        ) SetupMocks()
    {
        var cardServiceMock = new Mock<ICardService<ZzzFullAvatarData>>();
        var characterCacheMock = new Mock<ICharacterCacheService>();
        var aliasServiceMock = new Mock<IAliasService>();
        var characterApiMock = new Mock<ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext>>();
        var wikiApiMock = new Mock<IApiService<JsonNode, WikiApiContext>>();
        var imageRepositoryMock = new Mock<IImageRepository>();
        var imageUpdaterMock = new Mock<IImageUpdaterService>();
        var metricsMock = new Mock<IApplicationMetrics>();
        var gameRoleApiMock = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        var attachmentStorageMock = new Mock<IAttachmentStorageService>();
        var portraitConfigMock = new Mock<ICharacterPortraitConfigService>();
        var userPortraitServiceMock = new Mock<IUserPortraitService>();
        var loggerMock = new Mock<ILogger<ZzzCharacterApplicationService>>();

        aliasServiceMock.Setup(x => x.GetAliases(It.IsAny<Game>())).Returns([]);

        attachmentStorageMock.Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        attachmentStorageMock.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var userContext = m_DbFactory.CreateDbContext<UserDbContext>();

        var entryPageApiMock = new Mock<IApiService<ZzzCharacterEntryPageList, ZzzCharacterEntryPageApiContext>>();

        var portraitMatcherMock = new Mock<IPortraitMatcher>();
        var imageFetcherMock = new Mock<IImageFetcher>();
        imageFetcherMock.Setup(x => x.FetchBytesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreatePortraitBytes(1));
        portraitMatcherMock.Setup(x => x.MatchAsync(It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((true, 1f));
        m_PortraitMatcherMock = portraitMatcherMock;
        m_ImageFetcherMock = imageFetcherMock;
        m_UserPortraitServiceMock = userPortraitServiceMock;

        var service = new ZzzCharacterApplicationService(
            Metadata,
            cardServiceMock.Object,
            imageUpdaterMock.Object,
            imageRepositoryMock.Object,
            characterApiMock.Object,
            characterCacheMock.Object,
            aliasServiceMock.Object,
            wikiApiMock.Object,
            metricsMock.Object,
            gameRoleApiMock.Object,
            userContext,
            attachmentStorageMock.Object,
            portraitConfigMock.Object,
            userPortraitServiceMock.Object,
            entryPageApiMock.Object,
            portraitMatcherMock.Object,
            imageFetcherMock.Object,
            loggerMock.Object);

        return (service, characterApiMock, characterCacheMock, aliasServiceMock, imageRepositoryMock, imageUpdaterMock, gameRoleApiMock,
            wikiApiMock, cardServiceMock, metricsMock, attachmentStorageMock, userContext, portraitConfigMock, entryPageApiMock);
    }

    private (
        ZzzCharacterApplicationService Service,
        Mock<ICharacterApiService<ZzzBasicAvatarData, ZzzFullAvatarData, CharacterApiContext>> CharacterApiMock,
        Mock<ICharacterCacheService> CharacterCacheMock,
        Mock<IImageRepository> ImageRepositoryMock,
        Mock<IApiService<GameProfileDto, GameRoleApiContext>> GameRoleApiMock,
        Mock<IAttachmentStorageService> AttachmentStorageMock,
        UserDbContext UserContext,
        Mock<ICharacterPortraitConfigService> PortraitConfigMock
        ) SetupIntegrationTest()
    {
        // Use real card service with MongoTestHelper for image repository
        var cardService = new ZzzCharacterCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            Mock.Of<IApplicationMetrics>());

        var characterCacheMock = new Mock<ICharacterCacheService>();
        var aliasServiceMock = new Mock<IAliasService>();
        var characterApiMock = new Mock<ICharacterApiService<ZzzBasicAvatarData,
            ZzzFullAvatarData, CharacterApiContext>>();
        var imageRepositoryMock = new Mock<IImageRepository>();

        aliasServiceMock.Setup(x => x.GetAliases(It.IsAny<Game>())).Returns([]);
        imageRepositoryMock.Setup(x => x.FileExistsAsync(It.IsAny<string>())).ReturnsAsync(true);

        var httpClientFactoryMock = new Mock<IHttpClientFactory>();
        httpClientFactoryMock.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var imageUpdaterService = new ImageUpdaterService(
            S3TestHelper.Instance.ImageRepository,
            httpClientFactoryMock.Object,
            Mock.Of<ILogger<ImageUpdaterService>>());

        var gameRoleApiMock = new Mock<IApiService<GameProfileDto, GameRoleApiContext>>();
        var attachmentStorageMock = new Mock<IAttachmentStorageService>();
        var portraitConfigMock = new Mock<ICharacterPortraitConfigService>();
        var loggerMock = new Mock<ILogger<ZzzCharacterApplicationService>>();

        attachmentStorageMock.Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        attachmentStorageMock.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var wikiApiMock = new Mock<IApiService<JsonNode, WikiApiContext>>();
        var metricsMock = new Mock<IApplicationMetrics>();

        // Initialize card service
        cardService.InitializeAsync().Wait();

        var userContext = m_DbFactory.CreateDbContext<UserDbContext>();

        var service = new ZzzCharacterApplicationService(
            Metadata,
            cardService,
            imageUpdaterService,
            imageRepositoryMock.Object,
            characterApiMock.Object,
            characterCacheMock.Object,
            aliasServiceMock.Object,
            wikiApiMock.Object,
            metricsMock.Object,
            gameRoleApiMock.Object,
            userContext,
            attachmentStorageMock.Object,
            portraitConfigMock.Object,
            Mock.Of<IUserPortraitService>(),
            Mock.Of<IApiService<ZzzCharacterEntryPageList, ZzzCharacterEntryPageApiContext>>(),
            Mock.Of<IPortraitMatcher>(),
            Mock.Of<IImageFetcher>(),
            loggerMock.Object);

        return (service, characterApiMock, characterCacheMock, imageRepositoryMock, gameRoleApiMock, attachmentStorageMock, userContext, portraitConfigMock);
    }

    private (
        ZzzCharacterApplicationService Service,
        IAttachmentStorageService AttachmentStorageService,
        Dictionary<string, MemoryStream> StoredAttachments,
        UserDbContext UserContext
        ) SetupRealApiIntegrationTest()
    {
        // Use all real services - no mocks
        var cardService = new ZzzCharacterCardService(
            Metadata,
            S3TestHelper.Instance.ImageRepository,
            Mock.Of<ILogger<ZzzCharacterCardService>>(),
            Mock.Of<IApplicationMetrics>());

        // Real HTTP client factory
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        // Simple in-memory cache service for tests
        var cacheServiceMock = new Mock<ICacheService>();
        cacheServiceMock.Setup(x => x.GetAsync<ZzzBasicAvatarData>(It.IsAny<string>()))
            .ReturnsAsync((ZzzBasicAvatarData?)null);
        cacheServiceMock.Setup(x => x.GetAsync<ZzzFullAvatarData>(It.IsAny<string>()))
            .ReturnsAsync((ZzzFullAvatarData?)null);

        // Real character API service
        var characterApiService = new ZzzCharacterApiService(
            cacheServiceMock.Object,
            httpClientFactory.Object,
            Mock.Of<ILogger<ZzzCharacterApiService>>());

        // Mock character cache service (we don't need real character/alias data from DB)
        var characterCacheServiceMock = new Mock<ICharacterCacheService>();
        var aliasServiceMock = new Mock<IAliasService>();
        aliasServiceMock.Setup(x => x.GetAliases(It.IsAny<Game>())).Returns([]);

        // Real wiki API service
        var wikiApiService = new WikiApiService(
            httpClientFactory.Object,
            Mock.Of<ILogger<WikiApiService>>());

        // Real game role API service
        var gameRoleApiService = new GameRoleApiService(
            httpClientFactory.Object,
            Mock.Of<ICacheService>(),
            Mock.Of<ILogger<GameRoleApiService>>());

        // Real image updater service
        var imageUpdaterService = new ImageUpdaterService(
            S3TestHelper.Instance.ImageRepository,
            httpClientFactory.Object,
            Mock.Of<ILogger<ImageUpdaterService>>());

        // Mock metrics (don't want to send real metrics in tests)
        var metricsMock = new Mock<IApplicationMetrics>();

        // Initialize card service
        cardService.InitializeAsync().Wait();

        var storedAttachments = new Dictionary<string, MemoryStream>();
        var attachmentStorageMock = new Mock<IAttachmentStorageService>();
        attachmentStorageMock.Setup(x => x.ExistsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, CancellationToken _) => storedAttachments.ContainsKey(name));
        attachmentStorageMock.Setup(x => x.StoreAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string name, Stream stream, CancellationToken _) =>
            {
                MemoryStream copy = new();
                if (stream.CanSeek) stream.Position = 0;
                stream.CopyTo(copy);
                copy.Position = 0;
                storedAttachments[name] = copy;
                return true;
            });

        var userContext = m_DbFactory.CreateDbContext<UserDbContext>();

        var service = new ZzzCharacterApplicationService(
            Metadata,
            cardService,
            imageUpdaterService,
            S3TestHelper.Instance.ImageRepository,
            characterApiService,
            characterCacheServiceMock.Object,
            aliasServiceMock.Object,
            wikiApiService,
            metricsMock.Object,
            gameRoleApiService,
            userContext,
            attachmentStorageMock.Object,
            Mock.Of<ICharacterPortraitConfigService>(),
            Mock.Of<IUserPortraitService>(),
            Mock.Of<IApiService<ZzzCharacterEntryPageList, ZzzCharacterEntryPageApiContext>>(),
            Mock.Of<IPortraitMatcher>(),
            Mock.Of<IImageFetcher>(),
            Mock.Of<ILogger<ZzzCharacterApplicationService>>());

        return (service, attachmentStorageMock.Object, storedAttachments, userContext);
    }

    private static IApplicationContext CreateContext(ulong userId, ulong ltUid, string lToken, params (string Key, object Value)[] parameters)
    {
        var mock = new Mock<IApplicationContext>();
        mock.Setup(x => x.UserId).Returns(userId);
        mock.SetupGet(x => x.LtUid).Returns(ltUid);
        mock.SetupGet(x => x.LToken).Returns(lToken);

        var paramDict = parameters.ToDictionary(k => k.Key, v => v.Value?.ToString());
        mock.Setup(x => x.GetParameter(It.IsAny<string>()))
            .Returns((string key) => paramDict.GetValueOrDefault(key));

        return mock.Object;
    }

    private static GameProfileDto CreateTestProfile()
    {
        return new GameProfileDto
        {
            GameUid = "1000000000",
            Nickname = "TestPlayer",
            Level = 60
        };
    }

    private static List<ZzzBasicAvatarData> CreateBasicCharacterList()
    {
        return
        [
            new ZzzBasicAvatarData
            {
                Id = 1,
                Name = "Jane",
                FullName = "Jane Doe",
                CampName = "Unknown",
                Rarity = "S",
                GroupIconPath = "icon",
                HollowIconPath = "hollow",
                RoleSquareUrl = "url",
                AwakenState = "0"
            },
            new ZzzBasicAvatarData
            {
                Id = 2,
                Name = "Miyabi",
                FullName = "Hoshimi Miyabi",
                CampName = "Section 6",
                Rarity = "S",
                GroupIconPath = "icon",
                HollowIconPath = "hollow",
                RoleSquareUrl = "url",
                AwakenState = "0"
            }
        ];
    }

    private static async Task<ZzzFullAvatarData> LoadTestDataAsync(string filename)
    {
        var filePath = Path.Combine(TestDataPath, filename);
        var json = await File.ReadAllTextAsync(filePath);
        var result = JsonSerializer.Deserialize<ZzzFullAvatarData>(json);

        return result ?? throw new InvalidOperationException($"Failed to deserialize {filename}");
    }

    private static byte[] CreatePortraitBytes(byte marker)
    {
        using var image = new Image<Rgba32>(16, 16);
        image[8, 8] = new Rgba32(marker, 100, 100, 255);
        using var stream = new MemoryStream();
        image.SaveAsPng(stream);
        stream.WriteByte(marker);
        return stream.ToArray();
    }

    private static JsonNode CreateWikiGalleryNode(params string[] imageUrls)
    {
        var galleryData = JsonSerializer.Serialize(new
        {
            list = imageUrls.Select(img => new { img })
        });

        return new JsonObject
        {
            ["data"] = new JsonObject
            {
                ["page"] = new JsonObject
                {
                    ["modules"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["components"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["component_id"] = "gallery_character",
                                    ["data"] = galleryData
                                }
                            }
                        }
                    }
                }
            }
        };
    }

    private sealed class AttachmentNameBuilder : BaseAttachmentApplicationService
    {
        private AttachmentNameBuilder() : base(null!, null!, null!, null!)
        {
        }

        public static string BuildName<TData>(
            string game,
            string mode,
            string rendererVersion,
            TData data,
            GameProfileDto profile,
            object? effectiveInputs) =>
            GetCardFileName(game, mode, rendererVersion, data, profile, effectiveInputs);

        protected override Task<CommandResult> ExecuteCommandAsync(
            IApplicationContext context,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(CommandResult.Success(CharacterCardsOutcome.Create(Game.ZenlessZoneZero, null, [])));
    }

    private static UserProfileModel SeedUserProfile(UserDbContext userContext, ulong userId, int profileId, ulong ltUid)
    {
        var user = new UserModel
        {
            Id = (long)userId,
            Timestamp = DateTime.UtcNow
        };

        var profile = new UserProfileModel
        {
            Id = profileId,
            User = user,
            UserId = user.Id,
            ProfileId = profileId,
            LtUid = (long)ltUid,
            LToken = "test"
        };

        user.Profiles.Add(profile);
        userContext.Users.Add(user);
        userContext.SaveChanges();
        return profile;
    }

    #endregion
}
