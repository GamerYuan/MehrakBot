using System.Net;
using System.Net.Sockets;
using Mehrak.ServiceDefaults.Tests;
using Microsoft.Extensions.Configuration;

namespace Mehrak.ServiceDefaults.IntegrationTests;

[TestFixture]
public sealed class IssuedWorkloadCertificateTests
{
    [TestCase("bot", "application")]
    [TestCase("dashboard", "application")]
    [TestCase("application", "image-processor")]
    [TestCase("dashboard", "image-processor")]
    [Explicit("Requires externally issued development mTLS bundles. See docs/mtls.md.")]
    public async Task IssuedCertificatesConnectOverHttp2(string clientWorkload, string serverWorkload)
    {
        var bundleDirectory = GetBundleDirectory();
        var caPath = Path.Combine(bundleDirectory, "ca.pem");
        var passwordFile = Environment.GetEnvironmentVariable("MEHRAK_MTLS_BUNDLE_PASSWORD_FILE");
        var password = string.IsNullOrWhiteSpace(passwordFile)
            ? Environment.GetEnvironmentVariable("Mtls__CertificatePassword")
            : (await File.ReadAllTextAsync(passwordFile)).TrimEnd('\r', '\n');

        var listener = serverWorkload switch
        {
            "application" => MutualTlsListener.Application,
            "image-processor" => MutualTlsListener.ImageProcessor,
            _ => throw new ArgumentOutOfRangeException(nameof(serverWorkload), serverWorkload, null)
        };
        await using var server = await MutualTlsTestServer.StartAsync(
            Path.Combine(bundleDirectory, $"{serverWorkload}.p12"), caPath, listener, password);
        var useComposeHostnames = Environment.GetEnvironmentVariable("MEHRAK_MTLS_USE_COMPOSE_HOSTNAMES") == "1";
        var address = new UriBuilder(server.HttpsAddress) { Host = useComposeHostnames ? serverWorkload : "localhost" }.Uri;
        using var identity = MutualTlsIdentity.Load(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Mtls:CertificatePath"] = Path.Combine(bundleDirectory, $"{clientWorkload}.p12"),
                ["Mtls:CaCertificatePath"] = caPath,
                ["Mtls:CertificatePassword"] = password
            }).Build(), MutualTlsUsage.Client);
        using var handler = identity.CreateClientHandler(address);
        if (useComposeHostnames)
        {
            // Dial the test listener without replacing the hostname used for TLS verification.
            handler.ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, server.ListenPort, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        using var http = new HttpClient(handler, disposeHandler: false)
        {
            BaseAddress = address,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Timeout = TimeSpan.FromSeconds(15)
        };
        using var response = await http.GetAsync("/");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(response.Version, Is.EqualTo(HttpVersion.Version20));
            Assert.That(body, Is.EqualTo("mtls-ok"));
        });
    }

    private static string GetBundleDirectory()
    {
        var directory = Environment.GetEnvironmentVariable("MEHRAK_MTLS_BUNDLE_DIR");
        if (Path.IsPathFullyQualified(directory ?? ""))
            return Path.GetFullPath(directory!);

        for (var parent = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
             parent is not null;
             parent = parent.Parent)
        {
            // The Git marker is a file in a linked worktree and a directory in the main checkout.
            var git = Path.Combine(parent.FullName, ".git");
            if (File.Exists(git) || Directory.Exists(git))
                return Path.GetFullPath(
                    string.IsNullOrWhiteSpace(directory) ? "MehrakBot/certificates/mtls" : directory,
                    parent.FullName);
        }

        throw new InvalidOperationException(
            "Cannot locate the checkout. Set MEHRAK_MTLS_BUNDLE_DIR to the absolute development bundle directory.");
    }
}
