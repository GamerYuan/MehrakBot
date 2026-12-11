using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace Mehrak.Dashboard.Shared.Auth;

/// <summary>
/// Loads the independent symmetric keys that protect OpenIddict client state.
/// Keys are read from files so Compose can mount them as secrets without
/// exposing key material through environment variables.
/// </summary>
internal static class DashboardOAuthStateKeys
{
    internal const string EncryptionKeyPathConfigurationKey = "Dashboard:OAuthState:EncryptionKeyPath";
    internal const string SigningKeyPathConfigurationKey = "Dashboard:OAuthState:SigningKeyPath";
    internal const int KeySizeInBytes = 32;

    // Aspire runs without key provisioning. These process-lifetime keys are
    // intentionally ephemeral: restarting the process invalidates in-flight
    // login state instead of persisting development keys.
    private static readonly (SymmetricSecurityKey Encryption, SymmetricSecurityKey Signing) DevelopmentKeys =
        CreateDevelopmentKeys();

    internal static void Configure(OpenIddictClientBuilder builder, IConfiguration configuration,
        IHostEnvironment environment)
    {
        var (encryptionKeyPathPresent, encryptionKeyPath) =
            ReadSetting(configuration, EncryptionKeyPathConfigurationKey);
        var (signingKeyPathPresent, signingKeyPath) =
            ReadSetting(configuration, SigningKeyPathConfigurationKey);

        if (environment.IsDevelopment() && !encryptionKeyPathPresent && !signingKeyPathPresent)
        {
            builder.AddEncryptionKey(DevelopmentKeys.Encryption)
                .AddSigningKey(DevelopmentKeys.Signing);
            return;
        }

        var encryptionKey = LoadKey(encryptionKeyPathPresent, encryptionKeyPath,
            EncryptionKeyPathConfigurationKey, "encryption");
        var signingKey = LoadKey(signingKeyPathPresent, signingKeyPath,
            SigningKeyPathConfigurationKey, "signing");

        if (CryptographicOperations.FixedTimeEquals(encryptionKey, signingKey))
        {
            CryptographicOperations.ZeroMemory(encryptionKey);
            CryptographicOperations.ZeroMemory(signingKey);
            throw new InvalidOperationException(
                $"{SigningKeyPathConfigurationKey} must not contain the same key as " +
                $"{EncryptionKeyPathConfigurationKey}; the OAuth state encryption and signing keys must be independent.");
        }

        builder.AddEncryptionKey(new SymmetricSecurityKey(encryptionKey))
            .AddSigningKey(new SymmetricSecurityKey(signingKey));
    }

    private static (bool IsPresent, string? Path) ReadSetting(IConfiguration configuration,
        string configurationKey)
    {
        var value = configuration[configurationKey];
        var isPresent = value is not null || IsKeyPresent(configuration, configurationKey);
        return (isPresent, string.IsNullOrWhiteSpace(value) ? null : value);
    }

    // IConfigurationSection.Exists() reports false for an explicitly null scalar, so walk the
    // provider-reported children to distinguish an absent setting from a present but blank one.
    private static bool IsKeyPresent(IConfiguration configuration, string configurationKey)
    {
        var section = configuration;
        foreach (var segment in configurationKey.Split(':'))
        {
            var child = section.GetChildren()
                .FirstOrDefault(candidate => string.Equals(candidate.Key, segment, StringComparison.OrdinalIgnoreCase));
            if (child is null)
                return false;
            section = child;
        }

        return true;
    }

    private static byte[] LoadKey(bool isPresent, string? path, string configurationKey, string purpose)
    {
        if (!isPresent)
        {
            throw new InvalidOperationException(
                $"{configurationKey} must be configured with a file containing the OAuth state {purpose} key.");
        }

        if (path is null)
        {
            throw new InvalidOperationException(
                $"{configurationKey} must specify a non-empty file path for the OAuth state {purpose} key.");
        }

        string contents;
        try
        {
            contents = File.ReadAllText(path).Trim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
        {
            throw new InvalidOperationException(
                $"The OAuth state {purpose} key file configured by {configurationKey} could not be read.");
        }

        if (contents.Length == 0)
        {
            throw new InvalidOperationException(
                $"The OAuth state {purpose} key file configured by {configurationKey} is empty; " +
                $"it must contain Base64 for exactly {KeySizeInBytes} bytes.");
        }

        byte[] key;
        try
        {
            key = Convert.FromBase64String(contents);
        }
        catch (FormatException)
        {
            throw new InvalidOperationException(
                $"The OAuth state {purpose} key file configured by {configurationKey} is not valid Base64.");
        }

        if (key.Length != KeySizeInBytes)
        {
            var actualLength = key.Length;
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException(
                $"The OAuth state {purpose} key file configured by {configurationKey} decodes to {actualLength} bytes; " +
                $"exactly {KeySizeInBytes} bytes are required.");
        }

        return key;
    }

    private static (SymmetricSecurityKey Encryption, SymmetricSecurityKey Signing) CreateDevelopmentKeys()
    {
        var encryptionKey = RandomNumberGenerator.GetBytes(KeySizeInBytes);
        byte[] signingKey;
        do
        {
            signingKey = RandomNumberGenerator.GetBytes(KeySizeInBytes);
        } while (CryptographicOperations.FixedTimeEquals(encryptionKey, signingKey));

        return (new SymmetricSecurityKey(encryptionKey), new SymmetricSecurityKey(signingKey));
    }
}
