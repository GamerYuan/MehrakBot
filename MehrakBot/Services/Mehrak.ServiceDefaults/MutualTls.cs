using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;

namespace Mehrak.ServiceDefaults;

/// <summary>
/// The TLS-only listener configuration for a service that accepts mTLS RPCs.
/// </summary>
public sealed record MutualTlsServerOptions(int ListenPort, int? HealthPort)
{
    public static MutualTlsServerOptions Load(IConfiguration configuration)
    {
        var section = configuration.GetSection("Mtls:Server");
        if (!section.GetChildren().Any())
            throw new InvalidOperationException(
                "Mtls:Server must be configured for a service that accepts mTLS RPCs.");

        var listenPort = ReadPort(section, "ListenPort", required: true)!.Value;
        var healthPort = ReadPort(section, "HealthPort", required: false);

        if (healthPort == listenPort)
            throw new InvalidOperationException(
                "Mtls:Server:HealthPort must differ from Mtls:Server:ListenPort.");

        return new MutualTlsServerOptions(listenPort, healthPort);
    }

    private static int? ReadPort(IConfigurationSection section, string key, bool required)
    {
        var value = section[key];
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required)
                throw new InvalidOperationException($"Mtls:Server:{key} must be configured.");
            return null;
        }

        if (!int.TryParse(value, out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException($"Mtls:Server:{key} must be a TCP port between 1 and 65535.");

        return port;
    }
}

/// <summary>
/// The local certificate usages a service requires. Services that only call other
/// services require <see cref="Client"/>; services that only accept RPCs require
/// <see cref="Server"/>; a service that does both requires both flags.
/// </summary>
[Flags]
public enum MutualTlsUsage
{
    None = 0,
    Client = 1,
    Server = 2
}

/// <summary>
/// Loads the process workload certificate and the dedicated private CA, validates
/// both, and builds pinned mTLS server/client configurations from them. Trust is
/// shared: a server accepts any leaf that chains to the configured CA and
/// explicitly carries clientAuth, and a client accepts any leaf that chains to
/// it, explicitly carries serverAuth, and matches the requested host.
/// </summary>
public sealed class MutualTlsIdentity : IDisposable
{
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string MlDsa87Oid = "2.16.840.1.101.3.4.3.19";

    private readonly X509Certificate2 m_Certificate;
    private readonly X509Certificate2 m_CaCertificate;
    private int m_Disposed;

    private MutualTlsIdentity(X509Certificate2 certificate, X509Certificate2 caCertificate)
    {
        m_Certificate = certificate;
        m_CaCertificate = caCertificate;
    }

    public static MutualTlsIdentity Load(IConfiguration configuration, MutualTlsUsage requiredUsages)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if ((requiredUsages & ~(MutualTlsUsage.Client | MutualTlsUsage.Server)) != 0)
            throw new ArgumentOutOfRangeException(nameof(requiredUsages), requiredUsages, null);

        var certificatePath = Path.GetFullPath(
            Require(configuration["Mtls:CertificatePath"], "Mtls:CertificatePath"));
        var caCertificatePath = Path.GetFullPath(
            Require(configuration["Mtls:CaCertificatePath"], "Mtls:CaCertificatePath"));
        var password = configuration["Mtls:CertificatePassword"];

        var certificate = LoadCertificate(certificatePath, password);
        X509Certificate2? caCertificate = null;
        try
        {
            caCertificate = LoadCaCertificate(caCertificatePath);
            ValidateIdentity(certificate, caCertificate, requiredUsages);
            return new MutualTlsIdentity(certificate, caCertificate);
        }
        catch
        {
            certificate.Dispose();
            caCertificate?.Dispose();
            throw;
        }
    }

    public static Uri RequireHttpsAddress(IConfiguration configuration, string connectionName)
    {
        var value = configuration.GetConnectionString(connectionName);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException(
                $"ConnectionStrings:{connectionName} must be configured for the mTLS RPC client.");

        if (!Uri.TryCreate(value, UriKind.Absolute, out var address) ||
            !string.Equals(address.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(address.Host))
            throw new InvalidOperationException(
                $"ConnectionStrings:{connectionName} must be an absolute https URI; got '{value}'.");

        return address;
    }

    /// <summary>
    /// Adds the pinned mTLS listener to Kestrel. Prefer
    /// <see cref="MutualTlsServerHostingExtensions.UseMutualTlsServer"/> so hosting URL
    /// preference is disabled as well.
    /// </summary>
    public void ConfigureServer(KestrelServerOptions kestrel, MutualTlsServerOptions server)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref m_Disposed) != 0, this);
        RequireEnhancedKeyUsage(m_Certificate, ServerAuthOid, "serverAuth");

        // Kestrel binds configuration-defined endpoints in addition to code-backed
        // listeners. Drop the loader so an ambient Kestrel:Endpoints section cannot
        // open an extra plaintext port next to the mTLS listener.
        kestrel.ConfigurationLoader = null;
        kestrel.AddServerHeader = false;
        kestrel.Listen(IPAddress.Any, server.ListenPort, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(https =>
            {
                https.ServerCertificate = m_Certificate;
                https.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                https.SslProtocols = SslProtocols.Tls13;
                https.CheckCertificateRevocation = false;

                // Validate the peer chain with the platform validator against the
                // dedicated CA instead of a process-wide trust store. The chain policy
                // requires clientAuth, and the callback additionally requires the
                // extension to be present: X509ChainPolicy.ApplicationPolicy alone
                // treats a certificate with no EKU extension as valid for every purpose.
                https.OnAuthenticate = (_, sslOptions) =>
                {
                    sslOptions.ClientCertificateRequired = true;
                    sslOptions.CertificateChainPolicy = CreateChainPolicy(ClientAuthOid);
                };
                https.ClientCertificateValidation = (certificate, _, errors) =>
                    ValidatePeer(certificate, errors, ClientAuthOid);
            });
        });

        if (server.HealthPort is { } healthPort)
        {
            // Plaintext readiness is bound to loopback and restricted to HTTP/1.1,
            // so gRPC (which requires HTTP/2) cannot be served on it.
            kestrel.Listen(IPAddress.Loopback, healthPort, listen => listen.Protocols = HttpProtocols.Http1);
        }
    }

    public SocketsHttpHandler CreateClientHandler(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref m_Disposed) != 0, this);
        RequireEnhancedKeyUsage(m_Certificate, ClientAuthOid, "clientAuth");

        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            EnableMultipleHttp2Connections = true,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = address.Host,
                EnabledSslProtocols = SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                ClientCertificates = new X509CertificateCollection { m_Certificate },
                // The platform still performs hostname matching against TargetHost;
                // this policy replaces only the trust root and pins serverAuth.
                CertificateChainPolicy = CreateChainPolicy(ServerAuthOid),
                // ApplicationPolicy does not reject an absent EKU extension, so require
                // serverAuth explicitly after the platform reports a clean chain and a
                // matching host name.
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    ValidatePeer(certificate, errors, ServerAuthOid)
            }
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref m_Disposed, 1) != 0)
            return;

        m_Certificate.Dispose();
        m_CaCertificate.Dispose();
    }

    private X509ChainPolicy CreateChainPolicy(string requiredEnhancedKeyUsage)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
            VerificationFlags = X509VerificationFlags.NoFlag
        };
        policy.CustomTrustStore.Add(m_CaCertificate);
        policy.ApplicationPolicy.Add(new Oid(requiredEnhancedKeyUsage));
        return policy;
    }

    private static void ValidateIdentity(
        X509Certificate2 certificate,
        X509Certificate2 caCertificate,
        MutualTlsUsage requiredUsages)
    {
        if (!certificate.HasPrivateKey)
            throw new InvalidOperationException("The mTLS workload certificate must include its private key.");

        if (!IsMlDsa87(certificate))
            throw new InvalidOperationException("The mTLS workload certificate must use an ML-DSA-87 key.");

        if (!HasLeafBasicConstraints(certificate))
            throw new InvalidOperationException(
                "The mTLS workload certificate must include a non-CA basic constraints extension.");

        var usages = GetEnhancedKeyUsages(certificate);
        if (!usages.Contains(ServerAuthOid) && !usages.Contains(ClientAuthOid))
            throw new InvalidOperationException(
                "The mTLS workload certificate must include serverAuth or clientAuth extended key usage.");

        if ((requiredUsages & MutualTlsUsage.Client) != 0)
            RequireEnhancedKeyUsage(certificate, ClientAuthOid, "clientAuth");
        if ((requiredUsages & MutualTlsUsage.Server) != 0)
            RequireEnhancedKeyUsage(certificate, ServerAuthOid, "serverAuth");

        ValidateCaCertificate(caCertificate);

        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(caCertificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;

        if (chain.Build(certificate))
            return;

        var statuses = string.Join(
            "; ",
            chain.ChainStatus.Select(status => $"{status.Status}: {status.StatusInformation?.Trim()}"));
        throw new InvalidOperationException(
            $"The mTLS workload certificate does not chain to the configured private CA. {statuses}");
    }

    private static void ValidateCaCertificate(X509Certificate2 caCertificate)
    {
        if (!IsMlDsa87(caCertificate))
            throw new InvalidOperationException("The private CA certificate must use an ML-DSA-87 key.");

        var basicConstraints = caCertificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .FirstOrDefault();
        if (basicConstraints is not { CertificateAuthority: true })
            throw new InvalidOperationException("The configured private CA certificate is not a CA.");

        var keyUsage = caCertificate.Extensions
            .OfType<X509KeyUsageExtension>()
            .FirstOrDefault();
        if (keyUsage is not null && !keyUsage.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign))
            throw new InvalidOperationException("The configured private CA certificate cannot sign certificates.");

        if (!caCertificate.SubjectName.RawData.AsSpan().SequenceEqual(caCertificate.IssuerName.RawData))
            throw new InvalidOperationException("The configured private CA certificate must be a self-issued root.");
    }

    private static bool ValidatePeer(
        X509Certificate? certificate,
        SslPolicyErrors errors,
        string requiredEnhancedKeyUsage) =>
        errors == SslPolicyErrors.None &&
        certificate is X509Certificate2 peer &&
        HasEnhancedKeyUsage(peer, requiredEnhancedKeyUsage);

    private static void RequireEnhancedKeyUsage(
        X509Certificate2 certificate,
        string requiredEnhancedKeyUsage,
        string usageName)
    {
        if (!HasEnhancedKeyUsage(certificate, requiredEnhancedKeyUsage))
            throw new InvalidOperationException(
                $"The mTLS workload certificate does not include the {usageName} extended key usage.");
    }

    private static X509Certificate2 LoadCertificate(string path, string? password)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"mTLS workload certificate file was not found: {path}", path);

        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(
                path,
                string.IsNullOrEmpty(password) ? null : password,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Could not load mTLS workload certificate '{path}'.", ex);
        }
    }

    private static X509Certificate2 LoadCaCertificate(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"mTLS private CA certificate file was not found: {path}", path);

        try
        {
            return X509Certificate2.CreateFromPem(File.ReadAllText(path));
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Could not load mTLS private CA certificate '{path}'.", ex);
        }
    }

    private static bool IsMlDsa87(X509Certificate2 certificate)
    {
        if (!string.Equals(certificate.GetKeyAlgorithm(), MlDsa87Oid, StringComparison.Ordinal))
            return false;

        try
        {
            using var key = certificate.GetMLDsaPublicKey();
            return key?.Algorithm == MLDsaAlgorithm.MLDsa87;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool HasLeafBasicConstraints(X509Certificate2 certificate)
    {
        var basicConstraints = certificate.Extensions
            .OfType<X509BasicConstraintsExtension>()
            .FirstOrDefault();
        return basicConstraints is { CertificateAuthority: false };
    }

    private static HashSet<string> GetEnhancedKeyUsages(X509Certificate2 certificate)
    {
        var extension = certificate.Extensions
            .OfType<X509EnhancedKeyUsageExtension>()
            .FirstOrDefault();
        if (extension is null)
            return [];

        return extension.EnhancedKeyUsages
            .Cast<Oid>()
            .Select(oid => oid.Value)
            .Where(value => value is not null)
            .Select(value => value!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static bool HasEnhancedKeyUsage(X509Certificate2 certificate, string requiredEnhancedKeyUsage) =>
        GetEnhancedKeyUsages(certificate).Contains(requiredEnhancedKeyUsage);

    private static string Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{key} must be configured.");
        return value.Trim();
    }
}

public static class MutualTlsServerHostingExtensions
{
    /// <summary>
    /// Registers the pinned mTLS listener and forces Kestrel to use code-backed
    /// listeners even when hosting URL configuration requests otherwise. Without the
    /// explicit preference override, <c>ASPNETCORE_PREFERHOSTINGURLS=true</c> makes
    /// Kestrel replace the mTLS listener with <c>ASPNETCORE_URLS</c>/<c>HTTP_PORTS</c>.
    /// </summary>
    public static IWebHostBuilder UseMutualTlsServer(
        this IWebHostBuilder webHost,
        MutualTlsIdentity identity,
        MutualTlsServerOptions server)
    {
        ArgumentNullException.ThrowIfNull(webHost);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(server);

        webHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, bool.FalseString);
        return webHost.ConfigureKestrel(options => identity.ConfigureServer(options, server));
    }
}

public static class MutualTlsApplicationBuilderExtensions
{
    /// <summary>
    /// Restricts the plaintext readiness listener to the health endpoints and rejects
    /// plaintext requests on every other local port. A listener displaced by hosting
    /// URL preference therefore cannot serve the application over plaintext.
    /// </summary>
    public static IApplicationBuilder UseMutualTlsHealthIsolation(
        this IApplicationBuilder app,
        MutualTlsServerOptions server)
    {
        if (server.HealthPort is not { } healthPort)
            return app;

        return app.Use(async (context, next) =>
        {
            if (!context.Request.IsHttps && context.Connection.LocalPort != healthPort)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            if (context.Connection.LocalPort == healthPort &&
                !context.Request.Path.StartsWithSegments("/health", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });
    }
}
