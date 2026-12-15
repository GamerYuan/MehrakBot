using System.Text.Json;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Services.Types;
using Mehrak.Application.Zzz;
using Mehrak.Application.Zzz.Character;
using Mehrak.Application.Zzz.CharList;
using Mehrak.Domain.Image;
using Mehrak.Domain.User.Models;
using Mehrak.GameApi.Zzz.Types;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using SixLabors.ImageSharp;

namespace Mehrak.Application.Rendering.Tests.Zzz;

public sealed class ZzzMetadataProviderTests
{
    private const string Sheet = """
        {
          "elements": { "501": { "name": "New Light", "asset": "light", "color": "#123456" } },
          "subElements": { "42": { "name": "Blue Light", "asset": "blue" } },
          "specialties": { "17": "New Role" }
        }
        """;

    private static readonly string Assets = Path.Combine(AppContext.BaseDirectory, "Assets", "Zzz");
    private string m_Directory = null!;

    [SetUp]
    public void SetUp()
    {
        m_Directory = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(m_Directory, "metadata.json"), Sheet);
        File.Copy(Path.Combine(Assets, "attribute_wind.png"), Path.Combine(m_Directory, "attribute_light.png"));
        File.Copy(Path.Combine(Assets, "attribute_ice.png"), Path.Combine(m_Directory, "attribute_blue.png"));
        File.Copy(Path.Combine(Assets, "profession_7.png"), Path.Combine(m_Directory, "profession_17.png"));
    }

    [TearDown]
    public void TearDown() => Directory.Delete(m_Directory, true);

    [Test]
    public void PackagedSheet_ResolvesExistingIconsAndSpecialties()
    {
        var metadata = new ZzzMetadataProvider();
        Assert.That(metadata.GetAttributeAsset(204, 0), Is.EqualTo("wind"));
        Assert.That(metadata.GetAttributeAsset(300, 0), Is.EqualTo("lumiflux"));
        Assert.That(metadata.GetAttributeAsset(202, 1), Is.EqualTo("frost"));
        Assert.That(metadata.Specialties[7], Is.EqualTo("Armorer"));
    }

    [Test]
    public void NewIds_ResolveIndependentlyOfDisplayNamesAndFallBackToBaseIcon()
    {
        var metadata = new ZzzMetadataProvider(m_Directory);
        Assert.That(metadata.GetElement(501)?.Name, Is.EqualTo("New Light"));
        Assert.That(metadata.GetElement(501)?.Color, Is.EqualTo(Color.ParseHex("#123456")));
        Assert.That(metadata.GetAttributeAsset(501, 42), Is.EqualTo("blue"));
        Assert.That(metadata.GetAttributeAsset(501, 999), Is.EqualTo("light"));
        Assert.That(metadata.GetAttributeAsset(999, 999), Is.Null);
        Assert.That(metadata.Specialties[17], Is.EqualTo("New Role"));
    }

    [Test]
    public void Fingerprint_ChangesWhenTheSheetChanges()
    {
        var original = new ZzzMetadataProvider(m_Directory);
        Assert.That(new ZzzMetadataProvider(m_Directory).Fingerprint, Is.EqualTo(original.Fingerprint));
        File.WriteAllText(Path.Combine(m_Directory, "metadata.json"), Sheet.Replace("New Role", "Renamed"));
        Assert.That(new ZzzMetadataProvider(m_Directory).Fingerprint, Is.Not.EqualTo(original.Fingerprint));
        Assert.That(original.Specialties[17], Is.EqualTo("New Role"));
    }

    [TestCase("501", "-1")]
    [TestCase("42", "0")]
    [TestCase("17", "0")]
    [TestCase("#123456", "#GGGGGG")]
    [TestCase("blue", "../blue")]
    [TestCase("New Role", " ")]
    public void InvalidSheet_IsRejected(string value, string replacement)
    {
        File.WriteAllText(Path.Combine(m_Directory, "metadata.json"), Sheet.Replace(value, replacement));
        Assert.Throws<InvalidDataException>(() => new ZzzMetadataProvider(m_Directory));
    }

    [TestCase("attribute_light.png")]
    [TestCase("attribute_blue.png")]
    [TestCase("profession_17.png")]
    public void MissingIcon_ReportsTheFile(string filename)
    {
        var path = Path.Combine(m_Directory, filename);
        File.Delete(path);
        var exception = Assert.Throws<FileNotFoundException>(() => new ZzzMetadataProvider(m_Directory));
        Assert.That(exception.FileName, Is.EqualTo(path));
    }

    [Test]
    public async Task BothRenderers_PreloadNewIdsAndRenderUnmappedAvatars()
    {
        var metadata = new ZzzMetadataProvider(m_Directory);
        var repository = new Mock<IImageRepository>();
        repository.Setup(x => x.ListFilesAsync("zzz/stats_", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Directory.GetFiles(Assets, "stats_*.png").Select(x => "zzz/" + Path.GetFileName(x)).ToList());
        repository.Setup(x => x.DownloadFileToStreamAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) =>
            {
                var file = Path.GetFileName(key);
                var path = new[] { m_Directory, Assets, Path.Combine(Assets, "TestAssets") }
                    .Select(dir => Path.Combine(dir, file)).First(File.Exists);
                return (Stream)new MemoryStream(File.ReadAllBytes(path));
            });

        var metrics = Mock.Of<IApplicationMetrics>();
        var character = new ZzzCharacterCardService(metadata, repository.Object,
            NullLogger<ZzzCharacterCardService>.Instance, metrics);
        var list = new ZzzCharListCardService(metadata, repository.Object,
            NullLogger<ZzzCharListCardService>.Instance, metrics);
        await character.InitializeAsync();
        await list.InitializeAsync();
        foreach (var key in new[] { "zzz/attribute_light.png", "zzz/attribute_blue.png", "zzz/profession_17.png" })
            repository.Verify(x => x.DownloadFileToStreamAsync(key, It.IsAny<CancellationToken>()), Times.Exactly(2));

        var profile = new GameProfileDto { GameUid = "123", Nickname = "Test", Level = 60 };
        var data = Path.Combine(AppContext.BaseDirectory, "TestData", "Zzz");
        var full = JsonSerializer.Deserialize<ZzzFullAvatarData>(File.ReadAllText(Path.Combine(data, "Jane_TestData.json")))!;
        var roster = JsonSerializer.Deserialize<ZzzBasicAvatarResponse>(
            File.ReadAllText(Path.Combine(data, "CharList_TestData_1.json")))!;
        using var card = await character.GetCardAsync(new BaseCardGenerationContext<ZzzFullAvatarData>(1, full, profile));
        using var listCard = await list.GetCardAsync(
            new BaseCardGenerationContext<(IEnumerable<ZzzBasicAvatarData>, IEnumerable<ZzzBuddyData>)>(
                1, (roster.AvatarList, []), profile));
        Assert.That(card.Length, Is.Positive);
        Assert.That(listCard.Length, Is.Positive);
    }
}
