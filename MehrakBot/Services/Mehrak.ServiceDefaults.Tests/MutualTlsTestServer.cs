using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Mehrak.ServiceDefaults.Tests;

/// <summary>
/// Starts a real Kestrel listener using the production mTLS server helper.
/// </summary>
internal sealed class MutualTlsTestServer : IAsyncDisposable
{
    private readonly WebApplication m_Application;
    private readonly X509Certificate2? m_OwnedCertificate;

    private MutualTlsTestServer(
        WebApplication application,
        int listenPort,
        int healthPort,
        bool configurationLoaderCleared,
        bool preferHostingUrls,
        X509Certificate2? ownedCertificate = null)
    {
        m_Application = application;
        ListenPort = listenPort;
        HealthPort = healthPort;
        ConfigurationLoaderCleared = configurationLoaderCleared;
        PreferHostingUrls = preferHostingUrls;
        m_OwnedCertificate = ownedCertificate;
    }

    public int ListenPort { get; }

    public int HealthPort { get; }

    public bool ConfigurationLoaderCleared { get; }

    public bool PreferHostingUrls { get; }

    public Uri HttpsAddress => new($"https://127.0.0.1:{ListenPort}");

    public Uri HealthAddress => new($"http://127.0.0.1:{HealthPort}");

    public static Task<MutualTlsTestServer> StartAsync(
        TestLeaf leaf,
        MutualTlsListener listener,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        string? serverUrls = null) =>
        StartAsync(leaf.Pkcs12Path, MutualTlsTestEnvironment.Pki.RootCa.CertificatePath,
            listener, leaf.Password, extraSettings, serverUrls);

    public static async Task<MutualTlsTestServer> StartAsync(
        string certificatePath,
        string caCertificatePath,
        MutualTlsListener listener,
        string? password = null,
        IReadOnlyDictionary<string, string?>? extraSettings = null,
        string? serverUrls = null)
    {
        var listenPort = GetFreePort();
        var healthPort = GetFreePort(excluding: listenPort);

        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Mtls:CertificatePath"] = certificatePath,
            ["Mtls:CaCertificatePath"] = caCertificatePath,
            ["Mtls:CertificatePassword"] = password,
            ["Mtls:Server:ListenPort"] = listenPort.ToString(),
            ["Mtls:Server:HealthPort"] = healthPort.ToString()
        };

        if (extraSettings is not null)
        {
            foreach (var (key, value) in extraSettings)
                settings[key] = value;
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);
        if (serverUrls is not null)
            builder.WebHost.UseSetting(WebHostDefaults.ServerUrlsKey, serverUrls);

        var identity = MutualTlsIdentity.Load(builder.Configuration, MutualTlsUsage.Server);
        try
        {
            var serverOptions = MutualTlsServerOptions.Load(builder.Configuration);
            builder.Services.AddSingleton(identity);
            builder.WebHost.UseMutualTlsServer(identity, serverOptions, listener);

            var application = builder.Build();
            try
            {
                application.UseMutualTlsHealthIsolation(serverOptions);
                application.MapGet("/", () => Results.Text("mtls-ok"));
                application.MapGet("/health/ready", () => Results.Text("healthy"));
                await application.StartAsync();
                var kestrel = application.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
                var addresses = application.Services
                    .GetRequiredService<IServer>()
                    .Features
                    .Get<IServerAddressesFeature>();
                return new MutualTlsTestServer(
                    application,
                    listenPort,
                    healthPort,
                    configurationLoaderCleared: kestrel.ConfigurationLoader is null,
                    preferHostingUrls: addresses?.PreferHostingUrls ?? true);
            }
            catch
            {
                await application.DisposeAsync();
                throw;
            }
        }
        catch
        {
            identity.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Starts a TLS 1.3/HTTP2 listener with the supplied server certificate without
    /// running it through <see cref="MutualTlsIdentity"/> first. This lets tests
    /// present a same-CA peer that the local identity checks would reject before a
    /// handshake, such as a leaf with no EKU extension.
    /// </summary>
    public static async Task<MutualTlsTestServer> StartWithRawServerCertificateAsync(TestLeaf leaf)
    {
        var listenPort = GetFreePort();
        var healthPort = GetFreePort(excluding: listenPort);
        var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            leaf.Pkcs12Path,
            string.IsNullOrEmpty(leaf.Password) ? null : leaf.Password,
            X509KeyStorageFlags.EphemeralKeySet);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, listenPort, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = certificate;
                    https.SslProtocols = SslProtocols.Tls13;
                });
            });
        });

        var application = builder.Build();
        try
        {
            application.MapGet("/", () => Results.Text("raw-tls-ok"));
            await application.StartAsync();
            return new MutualTlsTestServer(
                application,
                listenPort,
                healthPort,
                configurationLoaderCleared: false,
                preferHostingUrls: false,
                ownedCertificate: certificate);
        }
        catch
        {
            certificate.Dispose();
            await application.DisposeAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await m_Application.DisposeAsync();
        m_OwnedCertificate?.Dispose();
    }

    internal static int GetFreePort(int? excluding = null)
    {
        while (true)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            if (port != excluding)
                return port;
        }
    }
}
