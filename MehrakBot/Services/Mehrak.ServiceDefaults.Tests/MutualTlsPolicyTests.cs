using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;

namespace Mehrak.ServiceDefaults.Tests;

[TestFixture]
public sealed class MutualTlsPolicyTests
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    [Test]
    public void ServerOptionsRequireExplicitValidPorts()
    {
        Assert.Throws<InvalidOperationException>(() => MutualTlsServerOptions.Load(Configuration()));

        Assert.Throws<InvalidOperationException>(() => MutualTlsServerOptions.Load(Configuration(
            ("Mtls:Server:ListenPort", "0"))));

        Assert.Throws<InvalidOperationException>(() => MutualTlsServerOptions.Load(Configuration(
            ("Mtls:Server:ListenPort", "12000"),
            ("Mtls:Server:HealthPort", "12000"))));

        var options = MutualTlsServerOptions.Load(Configuration(
            ("Mtls:Server:ListenPort", "12000"),
            ("Mtls:Server:HealthPort", "12001")));

        Assert.Multiple(() =>
        {
            Assert.That(options.ListenPort, Is.EqualTo(12000));
            Assert.That(options.HealthPort, Is.EqualTo(12001));
        });
    }

    [Test]
    public void ConnectionStringsMustBeAbsoluteHttpsUris()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.RequireHttpsAddress(Configuration(), "application"));
        Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.RequireHttpsAddress(Configuration(
                ("ConnectionStrings:application", "http://application:12000")), "application"));
        Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.RequireHttpsAddress(Configuration(
                ("ConnectionStrings:application", "not-a-uri")), "application"));

        var address = MutualTlsIdentity.RequireHttpsAddress(Configuration(
            ("ConnectionStrings:application", "https://application:12000")), "application");
        Assert.That(address, Is.EqualTo(new Uri("https://application:12000")));
    }

    [Test]
    public void IdentityRejectsMissingConfigurationAndFiles()
    {
        Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(Configuration(), MutualTlsUsage.None));

        Assert.Throws<FileNotFoundException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration("missing.p12"), MutualTlsUsage.None));
    }

    [Test]
    public void IdentityLoadsPasswordProtectedPkcs12AndRejectsWrongPassword()
    {
        var leaf = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "password-protected",
            dnsName: "application",
            enhancedKeyUsage: "serverAuth,clientAuth",
            password: "correct-test-passphrase");

        using var identity = MutualTlsIdentity.Load(
            IdentityConfiguration(leaf, "correct-test-passphrase"), MutualTlsUsage.Client);
        Assert.That(identity, Is.Not.Null);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(leaf, "wrong-passphrase"), MutualTlsUsage.Client));
        Assert.That(ex!.Message, Does.Contain("Could not load"));
    }

    [Test]
    public void IdentityRejectsCertificatesFromAnotherCa()
    {
        var foreignCa = MutualTlsTestEnvironment.Pki.CreateCa("foreign");
        var foreignLeaf = MutualTlsTestEnvironment.Pki.GetLeaf(foreignCa, "application");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(foreignLeaf), MutualTlsUsage.None));
        Assert.That(ex!.Message, Does.Contain("does not chain"));
    }

    [Test]
    public void IdentityRejectsMissingIntermediate()
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var issuer = pki.CreateIntermediate(pki.RootCa, "omitted-issuer");
        var leaf = pki.GetLeaf(issuer, "bot");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(leaf), MutualTlsUsage.Client));
        Assert.That(ex!.Message, Does.Contain("does not chain"));
    }

    [Test]
    public void BundledIssuersDoNotBecomeTrustAnchors()
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var foreignRoot = pki.CreateCa("foreign-bundle-root");
        var foreignIssuer = pki.CreateIntermediate(foreignRoot, "foreign-bundle-issuer");
        var chain = pki.CombineCaCertificates("foreign-bundle-chain", foreignIssuer, foreignRoot);
        var leaf = pki.AddChainToBundle(pki.GetLeaf(foreignIssuer, "bot"), chain);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(leaf), MutualTlsUsage.Client));
        Assert.That(ex!.Message, Does.Contain("does not chain"));
    }

    [Test]
    public void ClientCanRebuildServerChainFromCaPemButCannotTrustAForeignIssuer()
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var issuer = pki.CreateIntermediate(pki.RootCa, "peer-issuer");
        var foreignIssuer = pki.CreateIntermediate(pki.CreateCa("other-root"), "other-issuer");
        var caPem = pki.CombineCaCertificates("peer-ca", pki.RootCa, issuer, foreignIssuer);
        using var bot = MutualTlsIdentity.Load(Configuration(
            ("Mtls:CertificatePath", MutualTlsTestEnvironment.GetLeaf("bot").Pkcs12Path),
            ("Mtls:CaCertificatePath", caPem)), MutualTlsUsage.Client);
        using var handler = bot.CreateClientHandler(new Uri("https://application:12000"));
        using var chain = new X509Chain { ChainPolicy = handler.SslOptions.CertificateChainPolicy! };
        using var server = X509CertificateLoader.LoadCertificateFromFile(pki.GetLeaf(issuer, "application").CertificatePath);
        using var foreign = X509CertificateLoader.LoadCertificateFromFile(pki.GetLeaf(foreignIssuer, "application").CertificatePath);

        Assert.That(chain.Build(server), Is.True);
        Assert.That(chain.Build(foreign), Is.False);
        Assert.That(chain.ChainPolicy.CustomTrustStore, Has.Count.EqualTo(1));
    }

    [Test]
    public void IdentityRejectsServerOnlyCertificateForClientStartup()
    {
        var serverOnly = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "startup-server-only",
            dnsName: "application",
            enhancedKeyUsage: "serverAuth");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(serverOnly), MutualTlsUsage.Client));
        Assert.That(ex!.Message, Does.Contain("clientAuth"));
    }

    [Test]
    public void IdentityRejectsClientOnlyCertificateForServerStartup()
    {
        var clientOnly = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "startup-client-only",
            dnsName: "application",
            enhancedKeyUsage: "clientAuth");

        var ex = Assert.Throws<InvalidOperationException>(() =>
            MutualTlsIdentity.Load(IdentityConfiguration(clientOnly), MutualTlsUsage.Server));
        Assert.That(ex!.Message, Does.Contain("serverAuth"));
    }

    [Test]
    public void ServerAndClientUsageAreEnforcedPerCertificate()
    {
        var serverOnly = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "server-only",
            dnsName: "application",
            enhancedKeyUsage: "serverAuth");
        var clientOnly = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "client-only",
            dnsName: "application",
            enhancedKeyUsage: "clientAuth");

        using var serverIdentity = MutualTlsIdentity.Load(IdentityConfiguration(serverOnly), MutualTlsUsage.Server);
        using var clientIdentity = MutualTlsIdentity.Load(IdentityConfiguration(clientOnly), MutualTlsUsage.Client);

        var serverOptions = ServerOptions(12000, 12001);
        Assert.Throws<InvalidOperationException>(() =>
            clientIdentity.ConfigureServer(new KestrelServerOptions(), serverOptions, MutualTlsListener.Application));

        var address = new Uri("https://application:12000");
        Assert.Throws<InvalidOperationException>(() =>
            serverIdentity.CreateClientHandler(address));
    }

    [Test]
    public void ClientHandlersPinThePrivateCaAndTlsPolicy()
    {
        using var bot = MutualTlsIdentity.Load(
            IdentityConfiguration(MutualTlsTestEnvironment.GetLeaf("bot")), MutualTlsUsage.Client);
        using var handler = bot.CreateClientHandler(new Uri("https://application:12000"));

        var sslOptions = handler.SslOptions;
        var policy = sslOptions.CertificateChainPolicy;
        using var caCertificate = X509Certificate2.CreateFromPem(
            File.ReadAllText(MutualTlsTestEnvironment.Pki.RootCa.CertificatePath));
        var caThumbprint = caCertificate.Thumbprint;

        Assert.Multiple(() =>
        {
            Assert.That(sslOptions.TargetHost, Is.EqualTo("application"));
            Assert.That(sslOptions.EnabledSslProtocols, Is.EqualTo(SslProtocols.Tls13));
            Assert.That(sslOptions.ApplicationProtocols, Does.Contain(SslApplicationProtocol.Http2));
            Assert.That(sslOptions.CertificateRevocationCheckMode, Is.EqualTo(X509RevocationMode.NoCheck));
            Assert.That(sslOptions.RemoteCertificateValidationCallback, Is.Not.Null);
            Assert.That(policy, Is.Not.Null);
            Assert.That(policy!.TrustMode, Is.EqualTo(X509ChainTrustMode.CustomRootTrust));
            Assert.That(policy.RevocationMode, Is.EqualTo(X509RevocationMode.NoCheck));
            Assert.That(policy.DisableCertificateDownloads, Is.True);
            Assert.That(policy.CustomTrustStore, Has.Count.EqualTo(1));
            Assert.That(policy.CustomTrustStore[0].Thumbprint, Is.EqualTo(caThumbprint));
            Assert.That(policy.ApplicationPolicy.Cast<Oid>().Select(oid => oid.Value),
                Is.EquivalentTo(new[] { ServerAuthOid }));
        });
    }

    private static IConfiguration Configuration(params (string Key, string Value)[] values)
    {
        var settings = values.ToDictionary(pair => pair.Key, pair => (string?)pair.Value, StringComparer.Ordinal);
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static IConfiguration IdentityConfiguration(TestLeaf leaf, string? password = null) =>
        IdentityConfiguration(leaf.Pkcs12Path, password ?? leaf.Password);

    private static IConfiguration IdentityConfiguration(string certificatePath, string? password = null) =>
        Configuration(
            ("Mtls:CertificatePath", certificatePath),
            ("Mtls:CaCertificatePath", MutualTlsTestEnvironment.Pki.RootCa.CertificatePath),
            ("Mtls:CertificatePassword", password ?? string.Empty));

    private static MutualTlsServerOptions ServerOptions(int listenPort, int healthPort) =>
        MutualTlsServerOptions.Load(Configuration(
            ("Mtls:Server:ListenPort", listenPort.ToString()),
            ("Mtls:Server:HealthPort", healthPort.ToString())));
}
