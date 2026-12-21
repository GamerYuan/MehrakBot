using System.Formats.Asn1;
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

/// <summary>The internal gRPC listener whose caller allowlist applies.</summary>
public enum MutualTlsListener
{
    Application = 1,
    ImageProcessor
}

/// <summary>
/// Loads a workload identity and its private CA. Servers require an authorized
/// caller URI SAN in addition to chain trust and clientAuth. Clients validate
/// chain trust, serverAuth, and the requested hostname.
/// </summary>
public sealed class MutualTlsIdentity : IDisposable
{
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string MlDsa87Oid = "2.16.840.1.101.3.4.3.19";
    private const string SubjectAlternativeNameOid = "2.5.29.17";
    private const string BotCallerUri = "urn:mehrak:service:bot";
    private const string DashboardCallerUri = "urn:mehrak:service:dashboard";
    private const string ApplicationCallerUri = "urn:mehrak:service:application";

    private static readonly Asn1Tag UriSanTag = new(TagClass.ContextSpecific, 6);

    private readonly SslStreamCertificateContext m_CertificateContext;
    private readonly X509Certificate2 m_CaCertificate;
    private readonly X509Certificate2[] m_CaIntermediates;
    private int m_Disposed;

    private X509Certificate2 Certificate => m_CertificateContext.TargetCertificate;

    private MutualTlsIdentity(
        SslStreamCertificateContext certificateContext, X509Certificate2 caCertificate, X509Certificate2[] caIntermediates)
    {
        m_CertificateContext = certificateContext;
        m_CaCertificate = caCertificate;
        m_CaIntermediates = caIntermediates;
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

        var bundle = LoadCertificateBundle(certificatePath, password);
        var caBundle = new X509Certificate2Collection();
        MutualTlsIdentity? identity = null;
        try
        {
            var workloadCertificates = bundle.Where(cert => cert.HasPrivateKey).ToArray();
            if (workloadCertificates.Length != 1)
                throw new InvalidOperationException("The mTLS workload bundle must contain exactly one certificate with a private key.");

            LoadCaBundle(caCertificatePath, caBundle);
            var roots = caBundle.Where(IsSelfIssued).ToArray();
            if (roots.Length != 1)
                throw new InvalidOperationException("The mTLS CA PEM must contain exactly one self-issued root certificate.");

            var certificate = workloadCertificates[0];
            var root = roots[0];
            ValidateIdentity(certificate, requiredUsages);
            ValidateCaCertificate(root);

            var caIntermediates = caBundle.Where(cert => !ReferenceEquals(cert, root)).ToArray();
            using var chain = new X509Chain { ChainPolicy = CreateChainPolicy(root, caIntermediates) };
            chain.ChainPolicy.ExtraStore.AddRange(bundle.Where(cert => !ReferenceEquals(cert, certificate)).ToArray());
            ValidateWorkloadChain(chain, certificate);

            // Only the validated chain goes on the wire. The root is the sole trust anchor,
            // even when the workload bundle or CA PEM contains other certificates.
            var intermediates = new X509Certificate2Collection(chain.ChainElements.Cast<X509ChainElement>()
                .Skip(1).SkipLast(1).Select(element => element.Certificate).ToArray());
            var trust = SslCertificateTrust.CreateForX509Collection(new X509Certificate2Collection(root),
                sendTrustInHandshake: false);
            var context = SslStreamCertificateContext.Create(certificate, intermediates, offline: true, trust: trust);
            identity = new MutualTlsIdentity(context, root, caIntermediates);
            return identity;
        }
        finally
        {
            foreach (var certificate in bundle)
            {
                if (!ReferenceEquals(certificate, identity?.Certificate))
                    certificate.Dispose();
            }
            if (identity is null)
            {
                foreach (var certificate in caBundle)
                    certificate.Dispose();
            }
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
    public void ConfigureServer(
        KestrelServerOptions kestrel, MutualTlsServerOptions server, MutualTlsListener listener)
    {
        ArgumentNullException.ThrowIfNull(kestrel);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref m_Disposed) != 0, this);
        RequireEnhancedKeyUsage(Certificate, ServerAuthOid, "serverAuth");
        var otherCallerUri = listener switch
        {
            MutualTlsListener.Application => BotCallerUri,
            MutualTlsListener.ImageProcessor => ApplicationCallerUri,
            _ => throw new ArgumentOutOfRangeException(nameof(listener), listener, null)
        };

        // Kestrel binds configuration-defined endpoints in addition to code-backed
        // listeners. Drop the loader so an ambient Kestrel:Endpoints section cannot
        // open an extra plaintext port next to the mTLS listener.
        kestrel.ConfigurationLoader = null;
        kestrel.AddServerHeader = false;
        kestrel.Listen(IPAddress.Any, server.ListenPort, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                // Supply the offline certificate context rather than having Kestrel rebuild
                // the server chain from the leaf. Require an explicit clientAuth EKU in
                // addition to the platform chain validation (which allows absent EKUs).
                OnConnection = _ => ValueTask.FromResult(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = m_CertificateContext,
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [SslApplicationProtocol.Http2],
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    CertificateChainPolicy = CreateChainPolicy(m_CaCertificate, m_CaIntermediates, ClientAuthOid),
                    RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                        certificate is X509Certificate2 peer &&
                        ValidatePeer(peer, errors, ClientAuthOid) &&
                        IsAuthorizedCaller(peer, otherCallerUri)
                })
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
        RequireEnhancedKeyUsage(Certificate, ClientAuthOid, "clientAuth");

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
                ClientCertificateContext = m_CertificateContext,
                // The platform still performs hostname matching against TargetHost;
                // this policy replaces only the trust root and pins serverAuth.
                CertificateChainPolicy = CreateChainPolicy(m_CaCertificate, m_CaIntermediates, ServerAuthOid),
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

        Certificate.Dispose();
        m_CaCertificate.Dispose();
        foreach (var intermediate in m_CaIntermediates)
            intermediate.Dispose();
    }

    private static X509ChainPolicy CreateChainPolicy(
        X509Certificate2 root, X509Certificate2[] caIntermediates, string? requiredEnhancedKeyUsage = null)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true,
            VerificationFlags = X509VerificationFlags.NoFlag
        };
        policy.CustomTrustStore.Add(root);
        // A resumed TLS session can restore only the peer leaf. Supply the missing
        // issuers for chain building without making them trust anchors.
        policy.ExtraStore.AddRange(caIntermediates);
        if (requiredEnhancedKeyUsage is not null)
            policy.ApplicationPolicy.Add(new Oid(requiredEnhancedKeyUsage));
        return policy;
    }

    private static void ValidateIdentity(X509Certificate2 certificate, MutualTlsUsage requiredUsages)
    {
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
    }

    private static void ValidateWorkloadChain(X509Chain chain, X509Certificate2 certificate)
    {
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
    }

    private static bool IsSelfIssued(X509Certificate2 certificate) =>
        certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData);

    private static bool ValidatePeer(
        X509Certificate? certificate,
        SslPolicyErrors errors,
        string requiredEnhancedKeyUsage) =>
        errors == SslPolicyErrors.None &&
        certificate is X509Certificate2 peer &&
        HasEnhancedKeyUsage(peer, requiredEnhancedKeyUsage);

    private static bool IsAuthorizedCaller(X509Certificate2 certificate, string otherCallerUri)
    {
        X509Extension? san = null;
        foreach (var extension in certificate.Extensions)
        {
            if (extension.Oid?.Value != SubjectAlternativeNameOid)
                continue;
            if (san is not null)
                return false;
            san = extension;
        }

        if (san is null)
            return false;

        try
        {
            // Compare the signed URI bytes as an IA5 string, without URI normalization.
            var reader = new AsnReader(san.RawData, AsnEncodingRules.DER);
            var names = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            string? callerUri = null;
            while (names.HasData)
            {
                if (!names.PeekTag().HasSameClassAndValue(UriSanTag))
                {
                    names.ReadEncodedValue();
                    continue;
                }

                if (callerUri is not null)
                    return false;

                callerUri = names.ReadCharacterString(UniversalTagNumber.IA5String, UriSanTag);
            }

            return callerUri == DashboardCallerUri || callerUri == otherCallerUri;
        }
        catch (AsnContentException)
        {
            return false;
        }
    }

    private static void RequireEnhancedKeyUsage(
        X509Certificate2 certificate,
        string requiredEnhancedKeyUsage,
        string usageName)
    {
        if (!HasEnhancedKeyUsage(certificate, requiredEnhancedKeyUsage))
            throw new InvalidOperationException(
                $"The mTLS workload certificate does not include the {usageName} extended key usage.");
    }

    private static X509Certificate2Collection LoadCertificateBundle(string path, string? password)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"mTLS workload certificate file was not found: {path}", path);

        try
        {
            return X509CertificateLoader.LoadPkcs12CollectionFromFile(
                path,
                string.IsNullOrEmpty(password) ? null : password,
                X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException($"Could not load mTLS workload certificate '{path}'.", ex);
        }
    }

    private static void LoadCaBundle(string path, X509Certificate2Collection certificates)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException($"mTLS private CA certificate file was not found: {path}", path);

        try
        {
            certificates.ImportFromPemFile(path);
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
        MutualTlsServerOptions server,
        MutualTlsListener listener)
    {
        ArgumentNullException.ThrowIfNull(webHost);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(server);

        webHost.UseSetting(WebHostDefaults.PreferHostingUrlsKey, bool.FalseString);
        return webHost.ConfigureKestrel(options => identity.ConfigureServer(options, server, listener));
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
