using System.Security.Claims;
using System.Security.Cryptography;
using Mehrak.Dashboard.Shared.Auth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moq;
using OpenIddict.Client;

namespace Mehrak.Dashboard.Tests.Auth;

/// <summary>
/// OpenIddict client state is protected by independent symmetric keys supplied
/// as file secrets. Production fails closed; development only falls back to
/// process-local keys when neither key path is configured.
/// </summary>
[TestFixture]
public class DashboardOAuthStateKeysTests
{
    private sealed class KeyFileDirectory : IDisposable
    {
        public string DirectoryPath { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"mehrak-oauth-state-{Guid.NewGuid():N}");

        public KeyFileDirectory()
        {
            Directory.CreateDirectory(DirectoryPath);
        }

        public string Write(string name, string contents)
        {
            var path = System.IO.Path.Combine(DirectoryPath, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(DirectoryPath, recursive: true);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of test-owned temporary files.
            }
        }
    }

    private static IConfiguration CreateConfiguration(params (string Key, string? Value)[] values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(entry => entry.Key, entry => entry.Value))
            .Build();
    }

    private static IHostEnvironment CreateEnvironment(string environmentName)
    {
        var environment = new Mock<IHostEnvironment>();
        environment.SetupGet(value => value.EnvironmentName).Returns(environmentName);
        return environment.Object;
    }

    private static OpenIddictClientOptions ResolveOptions(IConfiguration configuration, string environmentName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpenIddict()
            .AddClient(options =>
            {
                options.AllowAuthorizationCodeFlow();
                options.SetRedirectionEndpointUris("https://dashboard.example.com/auth/callback");
                DashboardOAuthStateKeys.Configure(options, configuration, CreateEnvironment(environmentName));
            });

        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<OpenIddictClientOptions>>().Value;
    }

    private static void AssertSymmetricCredentials(OpenIddictClientOptions options)
    {
        Assert.That(options.EncryptionCredentials, Has.Count.EqualTo(1));
        Assert.That(options.SigningCredentials, Has.Count.EqualTo(1));

        var encryption = options.EncryptionCredentials[0];
        var signing = options.SigningCredentials[0];

        Assert.That(encryption.Alg, Is.EqualTo(SecurityAlgorithms.Aes256KW));
        Assert.That(encryption.Enc, Is.EqualTo(SecurityAlgorithms.Aes256CbcHmacSha512));
        Assert.That(encryption.Key, Is.InstanceOf<SymmetricSecurityKey>());
        Assert.That(signing.Algorithm, Is.EqualTo(SecurityAlgorithms.HmacSha256));
        Assert.That(signing.Key, Is.InstanceOf<SymmetricSecurityKey>());

        var encryptionKey = (SymmetricSecurityKey)encryption.Key;
        var signingKey = (SymmetricSecurityKey)signing.Key;

        Assert.That(encryptionKey.Key, Has.Length.EqualTo(DashboardOAuthStateKeys.KeySizeInBytes));
        Assert.That(signingKey.Key, Has.Length.EqualTo(DashboardOAuthStateKeys.KeySizeInBytes));
        Assert.That(CryptographicOperations.FixedTimeEquals(encryptionKey.Key, signingKey.Key), Is.False,
            "The OAuth state encryption and signing keys must be independent.");
    }

    [Test]
    public async Task ResolvedCredentials_RoundTripSignedAndEncryptedStateToken()
    {
        var options = ResolveOptions(CreateConfiguration(), Environments.Development);
        var encryption = options.EncryptionCredentials[0];
        var signing = options.SigningCredentials[0];

        var handler = new JsonWebTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "https://dashboard.example.com",
            Audience = "mehrak-dashboard",
            Subject = new ClaimsIdentity([new Claim("state", "round-trip")]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = signing,
            EncryptingCredentials = encryption
        });

        Assert.That(token.Split('.'), Has.Length.EqualTo(5), "The state token must be encrypted.");

        var result = await handler.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = false,
            IssuerSigningKey = signing.Key,
            TokenDecryptionKey = encryption.Key
        });

        Assert.That(result.IsValid, Is.True, result.Exception?.Message);
        Assert.That(result.ClaimsIdentity.FindFirst("state")?.Value, Is.EqualTo("round-trip"));
    }

    [Test]
    public void Configure_ProductionWithValidKeyFiles_RegistersDistinctSymmetricCredentials()
    {
        using var directory = new KeyFileDirectory();
        var encryptionPath = directory.Write("encryption.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)) + "\n");
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)) + "\r\n");

        var options = ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production);

        AssertSymmetricCredentials(options);
    }

    [Test]
    public void Configure_DevelopmentWithoutKeyPaths_UsesStableProcessKeys()
    {
        var first = ResolveOptions(CreateConfiguration(), Environments.Development);
        var second = ResolveOptions(CreateConfiguration(), Environments.Development);

        AssertSymmetricCredentials(first);
        AssertSymmetricCredentials(second);

        var firstEncryption = (SymmetricSecurityKey)first.EncryptionCredentials[0].Key;
        var secondEncryption = (SymmetricSecurityKey)second.EncryptionCredentials[0].Key;
        var firstSigning = (SymmetricSecurityKey)first.SigningCredentials[0].Key;
        var secondSigning = (SymmetricSecurityKey)second.SigningCredentials[0].Key;

        Assert.That(firstEncryption.Key, Is.EqualTo(secondEncryption.Key));
        Assert.That(firstSigning.Key, Is.EqualTo(secondSigning.Key));
    }

    [TestCase("")]
    [TestCase("   ")]
    public void Configure_DevelopmentWithBlankKeyPath_FailsInsteadOfFallingBack(string blankPath)
    {
        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration((DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, blankPath)),
            Environments.Development));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("non-empty"));
    }

    [Test]
    public void Configure_DevelopmentWithExplicitNullKeyPath_FailsInsteadOfFallingBack()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey] = null
            })
            .Build();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ResolveOptions(configuration, Environments.Development));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("non-empty"));
    }

    [Test]
    public void Configure_DevelopmentWithOnlyEncryptionKeyPath_FailsInsteadOfFallingBack()
    {
        using var directory = new KeyFileDirectory();
        var encryptionPath = directory.Write("encryption.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration((DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath)),
            Environments.Development));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.SigningKeyPathConfigurationKey));
    }

    [Test]
    public void Configure_DevelopmentWithInvalidKeyFile_FailsInsteadOfFallingBack()
    {
        using var directory = new KeyFileDirectory();
        var encryptionPath = directory.Write("encryption.key", "not-base64");
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Development));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("Base64"));
    }

    [Test]
    public void Configure_ProductionWithoutKeyPaths_FailsClosed()
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            ResolveOptions(CreateConfiguration(), Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
    }

    [Test]
    public void Configure_ProductionWithOnlySigningKeyPath_ReportsMissingEncryptionKey()
    {
        using var directory = new KeyFileDirectory();
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration((DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
    }

    [Test]
    public void Configure_EmptyKeyFile_ReportsEmptyWithoutLeakingContents()
    {
        using var directory = new KeyFileDirectory();
        var encryptionPath = directory.Write("encryption.key", "\n");
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("empty"));
    }

    [Test]
    public void Configure_InvalidBase64_ReportsConfigurationKeyWithoutLeakingContents()
    {
        using var directory = new KeyFileDirectory();
        var contents = "this-is-not-base64-secret-material";
        var encryptionPath = directory.Write("encryption.key", contents);
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.ToString(), Does.Not.Contain(contents));
    }

    [Test]
    public void Configure_WrongKeyLength_ReportsLengthWithoutLeakingKey()
    {
        using var directory = new KeyFileDirectory();
        var encryptedContents = Convert.ToBase64String(
            RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes - 1));
        var encryptionPath = directory.Write("encryption.key", encryptedContents);
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("31 bytes"));
        Assert.That(exception.ToString(), Does.Not.Contain(encryptedContents));
    }

    [Test]
    public void Configure_UnreadableKeyFile_DoesNotLeakConfiguredPath()
    {
        using var directory = new KeyFileDirectory();
        const string sentinel = "synthetic-path-sentinel-do-not-leak";
        var missingEncryptionPath = System.IO.Path.Combine(directory.DirectoryPath, $"{sentinel}.key");
        var signingPath = directory.Write("signing.key",
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes)));

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, missingEncryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("could not be read"));
        Assert.That(exception.ToString(), Does.Not.Contain(sentinel));
    }

    [Test]
    public void Configure_IdenticalKeys_RejectsInsecureKeyReuse()
    {
        using var directory = new KeyFileDirectory();
        var key = RandomNumberGenerator.GetBytes(DashboardOAuthStateKeys.KeySizeInBytes);
        var encodedKey = Convert.ToBase64String(key);
        var encryptionPath = directory.Write("encryption.key", encodedKey);
        var signingPath = directory.Write("signing.key", encodedKey);

        var exception = Assert.Throws<InvalidOperationException>(() => ResolveOptions(
            CreateConfiguration(
                (DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey, encryptionPath),
                (DashboardOAuthStateKeys.SigningKeyPathConfigurationKey, signingPath)),
            Environments.Production));

        Assert.That(exception!.Message, Does.Contain(DashboardOAuthStateKeys.EncryptionKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain(DashboardOAuthStateKeys.SigningKeyPathConfigurationKey));
        Assert.That(exception.Message, Does.Contain("independent"));
        Assert.That(exception.ToString(), Does.Not.Contain(encodedKey));
    }
}
