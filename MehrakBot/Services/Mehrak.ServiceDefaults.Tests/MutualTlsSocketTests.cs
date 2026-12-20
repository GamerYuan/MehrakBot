using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Mehrak.ServiceDefaults.Tests;

[TestFixture]
[NonParallelizable]
public sealed class MutualTlsSocketTests
{
    private const string ApplicationLeaf = "application";
    private const string ImageProcessorLeaf = "image-processor";

    private MutualTlsTestServer m_Application = null!;
    private MutualTlsTestServer m_ImageProcessor = null!;
    private TestLeaf m_ServerOnlyClient = null!;
    private TestLeaf m_NoEkuClient = null!;

    [OneTimeSetUp]
    public async Task StartServers()
    {
        m_Application = await MutualTlsTestServer.StartAsync(
            MutualTlsTestEnvironment.GetLeaf(ApplicationLeaf), MutualTlsListener.Application);
        m_ImageProcessor = await MutualTlsTestServer.StartAsync(
            MutualTlsTestEnvironment.GetLeaf(ImageProcessorLeaf), MutualTlsListener.ImageProcessor);
        m_ServerOnlyClient = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "server-only-client",
            dnsName: "new-worker",
            enhancedKeyUsage: "serverAuth",
            callerUris: ["urn:mehrak:service:bot"]);
        m_NoEkuClient = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "no-eku-client",
            dnsName: "new-worker",
            enhancedKeyUsage: "",
            callerUris: ["urn:mehrak:service:bot"]);
    }

    [OneTimeTearDown]
    public async Task StopServers()
    {
        await m_ImageProcessor.DisposeAsync();
        await m_Application.DisposeAsync();
    }

    [TestCase("bot", ApplicationLeaf)]
    [TestCase("dashboard", ApplicationLeaf)]
    [TestCase(ApplicationLeaf, ImageProcessorLeaf)]
    [TestCase("dashboard", ImageProcessorLeaf)]
    public async Task CaIssuedClientCertificateCompletesHttp2RequestOverTls13(
        string clientWorkload,
        string serverWorkload)
    {
        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf(clientWorkload));
        var server = GetServer(serverWorkload);
        using var handler = client.CreateClientHandler(server.HttpsAddress);
        using var http = CreateHttpClient(handler, server.HttpsAddress);

        using var response = await http.GetAsync("/");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Version, Is.EqualTo(HttpVersion.Version20));
            Assert.That(body, Is.EqualTo("mtls-ok"));
        });
    }

    [Test]
    public async Task EachPeerPresentsItsOwnIntermediateToARootPinnedPeer()
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var serverIssuer = pki.CreateIntermediate(pki.RootCa, "server-issuer");
        var clientIssuer = pki.CreateIntermediate(pki.RootCa, "client-issuer");
        var serverLeaf = pki.GetLeaf(serverIssuer, ApplicationLeaf);
        var clientLeaf = pki.AddChainToBundle(pki.GetLeaf(clientIssuer, "bot"), clientIssuer.CertificatePath);
        var serverCaPem = pki.CombineCaCertificates("server-ca-bundle", serverIssuer, pki.RootCa);
        await using var server = await MutualTlsTestServer.StartAsync(
            serverLeaf.Pkcs12Path, serverCaPem, MutualTlsListener.Application, serverLeaf.Password);
        using var client = LoadIdentity(clientLeaf);
        using var handler = client.CreateClientHandler(server.HttpsAddress);
        using var http = CreateHttpClient(handler, server.HttpsAddress);

        using var response = await http.GetAsync("/");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Version, Is.EqualTo(HttpVersion.Version20));
    }

    [Test]
    public async Task ResumedConnectionRebuildsPeerChainsFromConfiguredIssuers()
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var serverIssuer = pki.CreateIntermediate(pki.RootCa, "resume-server-issuer");
        var clientIssuer = pki.CreateIntermediate(pki.RootCa, "resume-client-issuer");
        var caPem = pki.CombineCaCertificates("resume-ca", pki.RootCa, serverIssuer, clientIssuer);
        var serverLeaf = pki.GetLeaf(serverIssuer, ApplicationLeaf);
        await using var server = await MutualTlsTestServer.StartAsync(
            serverLeaf.Pkcs12Path, caPem, MutualTlsListener.Application);
        using var client = LoadIdentity(pki.GetLeaf(clientIssuer, "bot"), caPem);

        // OpenSSL session caching in .NET requires a DNS name rather than a literal IP.
        var address = new Uri($"https://localhost:{server.ListenPort}");
        using var handler = client.CreateClientHandler(address);
        using var http = CreateHttpClient(handler, address);
        Assert.That(await http.GetStringAsync("/"), Is.EqualTo("mtls-ok"));

        // A different port forces a new TCP connection to the same TLS server and hostname.
        await using var recorder = new TlsServerHelloRecorder(server.ListenPort);
        var body = await http.GetStringAsync($"https://localhost:{recorder.Port}/");
        var hello = await recorder.ServerHello.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(hello.Resumed, Is.True, "The server must select the previous session's ticket.");
        Assert.That(body, Is.EqualTo("mtls-ok"));
    }

    [TestCase(ApplicationLeaf, ApplicationLeaf)]
    [TestCase("bot", ImageProcessorLeaf)]
    public async Task CallerAuthorizedForAnotherListenerIsRejected(string clientWorkload, string serverWorkload)
    {
        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf(clientWorkload));
        var address = GetServer(serverWorkload).HttpsAddress;
        using var handler = client.CreateClientHandler(address);
        using var http = CreateHttpClient(handler, address);

        await AssertRejectedAsync(http, $"{clientWorkload} calling {serverWorkload}");
    }

    [TestCase("missing-uri")]
    [TestCase("unknown-uri", "urn:mehrak:service:new-worker")]
    [TestCase("case-variant-uri", "URN:mehrak:service:bot")]
    [TestCase("encoded-uri", "urn:mehrak:service:%62ot")]
    [TestCase("multiple-uris", "urn:mehrak:service:bot", "urn:mehrak:service:application")]
    [TestCase("duplicate-uri", "urn:mehrak:service:bot", "urn:mehrak:service:bot")]
    public async Task MissingUnknownOrAmbiguousCallerUriIsRejected(string keyName, params string[] callerUris)
    {
        var pki = MutualTlsTestEnvironment.Pki;
        var leaf = pki.CreateLeaf(pki.RootCa, keyName, "bot", "clientAuth", callerUris: callerUris);
        using var client = LoadIdentity(leaf);
        using var handler = client.CreateClientHandler(m_Application.HttpsAddress);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        await AssertRejectedAsync(http, keyName);
    }

    [Test]
    public async Task ClientCertificateWithoutClientAuthIsRejected()
    {
        using var certificate = LoadCertificate(m_ServerOnlyClient);
        using var handler = CreateHandler(certificate, trustServer: true);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        await AssertRejectedAsync(http, "a client certificate without the clientAuth EKU");
    }

    [Test]
    public async Task ClientCertificateWithoutAnyEkuIsRejected()
    {
        using var certificate = LoadCertificate(m_NoEkuClient);
        Assert.That(certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>(), Is.Empty,
            "The fixture leaf must not contain an EKU extension.");

        using var handler = CreateHandler(certificate, trustServer: true);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        await AssertRejectedAsync(http, "a same-CA client certificate with no EKU extension");
    }

    [Test]
    public async Task ServerCertificateWithoutAnyEkuIsRejected()
    {
        var noEkuServer = MutualTlsTestEnvironment.Pki.CreateLeaf(
            MutualTlsTestEnvironment.Pki.RootCa,
            keyName: "no-eku-server",
            dnsName: "127.0.0.1",
            enhancedKeyUsage: "");
        using (var certificate = LoadCertificate(noEkuServer))
        {
            Assert.That(certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>(), Is.Empty,
                "The fixture leaf must not contain an EKU extension.");
        }

        await using var server = await MutualTlsTestServer.StartWithRawServerCertificateAsync(noEkuServer);

        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf("bot"));
        using var handler = client.CreateClientHandler(server.HttpsAddress);
        using var http = CreateHttpClient(handler, server.HttpsAddress);

        await AssertRejectedAsync(http, "a same-CA server certificate with no EKU extension");
    }

    [Test]
    public async Task PlaintextRequestToTlsListenerIsRejected()
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, m_Application.ListenPort);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray());

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[256];
        int read;
        try
        {
            read = await stream.ReadAsync(buffer, timeout.Token);
        }
        catch (IOException)
        {
            read = 0;
        }

        Assert.That(Encoding.ASCII.GetString(buffer, 0, read), Does.Not.Contain("200"));
    }

    [Test]
    public void Tls12ClientIsRejected()
    {
        using var certificate = LoadCertificate(MutualTlsTestEnvironment.GetLeaf("bot"));
        using var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, m_Application.ListenPort);
        using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false,
            static (_, _, _, _) => true);

        var options = new SslClientAuthenticationOptions
        {
            TargetHost = "127.0.0.1",
            EnabledSslProtocols = SslProtocols.Tls12,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = new X509CertificateCollection { certificate }
        };

        try
        {
            ssl.AuthenticateAsClient(options);
            Assert.Fail("The TLS 1.2 handshake unexpectedly succeeded against a TLS 1.3-only listener.");
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException)
        {
            // A protocol_version alert or a closed transport both prove rejection.
        }
    }

    [Test]
    public async Task MissingClientCertificateIsRejected()
    {
        using var handler = CreateHandler(clientCertificate: null, trustServer: true);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        await AssertRejectedAsync(http, "a client without a certificate");
    }

    [Test]
    public async Task UntrustedClientCertificateIsRejected()
    {
        var foreignCa = MutualTlsTestEnvironment.Pki.CreateCa("socket-foreign");
        var foreignLeaf = MutualTlsTestEnvironment.Pki.GetLeaf(foreignCa, "bot");

        using var certificate = LoadCertificate(foreignLeaf);
        using var handler = CreateHandler(certificate, trustServer: true);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        await AssertRejectedAsync(http, "a client certificate from an untrusted CA");
    }

    [Test]
    public async Task ServerCertificateForAnotherHostnameIsRejected()
    {
        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf("bot"));
        var wrongHostAddress = new Uri($"https://127.0.0.2:{m_Application.ListenPort}");

        using var handler = client.CreateClientHandler(wrongHostAddress);
        using var http = CreateHttpClient(handler, wrongHostAddress);

        await AssertRejectedAsync(http, "a server certificate without the requested hostname");
    }

    [Test]
    public async Task HealthPortIsPlaintextHttp1AndOnlyServesHealthPaths()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        using var ready = await http.GetAsync(new Uri(m_Application.HealthAddress, "/health/ready"));
        using var blocked = await http.GetAsync(new Uri(m_Application.HealthAddress, "/"));
        using var unknownHealth = await http.GetAsync(new Uri(m_Application.HealthAddress, "/healthz"));

        Assert.Multiple(() =>
        {
            Assert.That(ready.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(blocked.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(unknownHealth.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        });
    }

    [Test]
    public async Task HealthEndpointIsAlsoReachableOverMutualTls()
    {
        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf("bot"));
        using var handler = client.CreateClientHandler(m_Application.HttpsAddress);
        using var http = CreateHttpClient(handler, m_Application.HttpsAddress);

        using var response = await http.GetAsync("/health/ready");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task HostingUrlsPreferHostingUrlsAndConfiguredEndpointsCannotDisplaceTheMutualTlsListeners()
    {
        var shadowPort = MutualTlsTestServer.GetFreePort();
        var urlsPort = MutualTlsTestServer.GetFreePort(excluding: shadowPort);
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Kestrel:EndpointDefaults:Protocols"] = "Http2",
            ["Kestrel:Endpoints:shadow:Url"] = $"http://127.0.0.1:{shadowPort}",
            ["Kestrel:Endpoints:shadow:Protocols"] = "Http2"
        };

        var previousPreference = Environment.GetEnvironmentVariable("ASPNETCORE_PREFERHOSTINGURLS");
        Environment.SetEnvironmentVariable("ASPNETCORE_PREFERHOSTINGURLS", "true");
        try
        {
            await using var server = await MutualTlsTestServer.StartAsync(
                MutualTlsTestEnvironment.GetLeaf(ApplicationLeaf),
                MutualTlsListener.Application,
                settings,
                serverUrls: $"http://127.0.0.1:{urlsPort}");

            using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf("bot"));
            using var handler = client.CreateClientHandler(server.HttpsAddress);
            using var http = CreateHttpClient(handler, server.HttpsAddress);
            using var response = await http.GetAsync("/");

            using var health = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            using var healthResponse = await health.GetAsync(new Uri(server.HealthAddress, "/health/ready"));

            Assert.Multiple(() =>
            {
                Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(healthResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(server.ConfigurationLoaderCleared, Is.True,
                    "The shared server helper must drop Kestrel's configuration endpoint loader.");
                Assert.That(server.PreferHostingUrls, Is.False,
                    "The shared server helper must disable Kestrel's hosting URL preference.");
            });

            await AssertPortClosedAsync(shadowPort);
            await AssertPortClosedAsync(urlsPort);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_PREFERHOSTINGURLS", previousPreference);
        }
    }

    [Test]
    public async Task OpenSslDefaultSelectsHybridGroupOnTheApplicationListener() =>
        await AssertOpenSslNegotiatesAsync(
            m_Application.ListenPort,
            MutualTlsTestEnvironment.GetLeaf("bot"),
            groups: null,
            expectedEvidence: "Negotiated TLS1.3 group: X25519MLKEM768");

    [Test]
    public async Task OpenSslDefaultSelectsHybridGroupOnTheImageProcessorListener() =>
        await AssertOpenSslNegotiatesAsync(
            m_ImageProcessor.ListenPort,
            MutualTlsTestEnvironment.GetLeaf(ApplicationLeaf),
            groups: null,
            expectedEvidence: "Negotiated TLS1.3 group: X25519MLKEM768");

    [Test]
    public async Task ClassicalGroupFallbackIsAllowed() =>
        await AssertOpenSslNegotiatesAsync(
            m_Application.ListenPort,
            MutualTlsTestEnvironment.GetLeaf("bot"),
            groups: "X25519",
            expectedEvidence: "Peer Temp Key: X25519");

    [Test]
    public async Task DotNetClientAndServerNegotiateHybridGroupOnTheWire()
    {
        await using var recorder = new TlsServerHelloRecorder(m_Application.ListenPort);
        using var client = LoadIdentity(MutualTlsTestEnvironment.GetLeaf("bot"));
        var proxyAddress = new Uri($"https://127.0.0.1:{recorder.Port}");
        using var handler = client.CreateClientHandler(proxyAddress);
        using var http = CreateHttpClient(handler, proxyAddress);

        using var response = await http.GetAsync("/");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var (group, _) = await recorder.ServerHello.WaitAsync(TimeSpan.FromSeconds(10));
        TestContext.Progress.WriteLine(
            $"dotnet-to-dotnet ServerHello key_share group=0x{group:X4}");
        Assert.That(group, Is.EqualTo(TlsServerHelloRecorder.X25519MlKem768),
            "The .NET client and listener did not negotiate X25519MLKEM768 on the wire.");
    }

    private MutualTlsTestServer GetServer(string workload) => workload switch
    {
        ApplicationLeaf => m_Application,
        ImageProcessorLeaf => m_ImageProcessor,
        _ => throw new ArgumentOutOfRangeException(nameof(workload), workload, null)
    };

    private static MutualTlsIdentity LoadIdentity(TestLeaf leaf, string? caPem = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Mtls:CertificatePath"] = leaf.Pkcs12Path,
            ["Mtls:CaCertificatePath"] = caPem ?? MutualTlsTestEnvironment.Pki.RootCa.CertificatePath
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return MutualTlsIdentity.Load(configuration, MutualTlsUsage.Client);
    }

    private static X509Certificate2 LoadCertificate(TestLeaf leaf) =>
        X509CertificateLoader.LoadPkcs12FromFile(
            leaf.Pkcs12Path,
            string.IsNullOrEmpty(leaf.Password) ? null : leaf.Password,
            X509KeyStorageFlags.EphemeralKeySet);

    private static SocketsHttpHandler CreateHandler(
        X509Certificate2? clientCertificate,
        bool trustServer)
    {
        return new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            SslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = "127.0.0.1",
                EnabledSslProtocols = SslProtocols.Tls13,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                ApplicationProtocols = [SslApplicationProtocol.Http2],
                ClientCertificates = clientCertificate is null
                    ? new X509CertificateCollection()
                    : new X509CertificateCollection { clientCertificate },
                RemoteCertificateValidationCallback = (_, _, _, _) => trustServer
            }
        };
    }

    private static HttpClient CreateHttpClient(SocketsHttpHandler handler, Uri baseAddress) => new(handler)
    {
        BaseAddress = baseAddress,
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        Timeout = TimeSpan.FromSeconds(15)
    };

    private static async Task AssertRejectedAsync(HttpClient http, string because)
    {
        try
        {
            using var response = await http.GetAsync("/");
            Assert.Fail($"{because} was accepted with HTTP {(int)response.StatusCode}.");
        }
        catch (HttpRequestException)
        {
            // The TLS handshake or the first HTTP/2 read failed, which is the expected rejection.
        }
        catch (AuthenticationException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static async Task AssertPortClosedAsync(int port)
    {
        using var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            Assert.Fail($"Port {port} was bound; only the mTLS and loopback health listeners may bind.");
        }
        catch (SocketException)
        {
            // Connection refused: the extra endpoint did not bind.
        }
    }

    private static async Task AssertOpenSslNegotiatesAsync(
        int port,
        TestLeaf clientLeaf,
        string? groups,
        string expectedEvidence)
    {
        var startInfo = new ProcessStartInfo("openssl")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in new[]
                 {
                     "s_client",
                     "-connect", $"127.0.0.1:{port}",
                     "-tls1_3",
                     "-cert", clientLeaf.CertificatePath,
                     "-key", clientLeaf.PrivateKeyPath,
                     "-CAfile", MutualTlsTestEnvironment.Pki.RootCa.CertificatePath,
                     "-verify_return_error",
                     "-verify_ip", "127.0.0.1",
                     "-alpn", "h2",
                     "-brief"
                 })
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (groups is not null)
        {
            startInfo.ArgumentList.Add("-groups");
            startInfo.ArgumentList.Add(groups);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start openssl s_client.");
        await process.StandardInput.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");
        process.StandardInput.Close();

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail("openssl s_client did not finish in time.");
        }

        var output = string.Concat(await stdout, await stderr);
        TestContext.Progress.WriteLine(
            $"openssl s_client port={port} groups={groups ?? "default"}: {output.Trim()}");
        Assert.Multiple(() =>
        {
            Assert.That(output, Does.Contain("Protocol version: TLSv1.3"), output);
            Assert.That(output, Does.Contain("Verification: OK"), output);
            Assert.That(output, Does.Contain(expectedEvidence), output);
        });
    }
}
