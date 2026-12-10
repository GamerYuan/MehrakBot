using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Mehrak.Dashboard.ReleaseNote;
using Mehrak.Dashboard.Shared.Auth;
using Mehrak.Dashboard.Shared.Services;
using Mehrak.Domain.Auth;
using Mehrak.Domain.Protobuf;
using Mehrak.Domain.Shared.Services;
using Mehrak.GameApi.GameRole;
using Mehrak.Infrastructure;
using Mehrak.Infrastructure.Auth;
using Mehrak.Infrastructure.Auth.Entities;
using Mehrak.Infrastructure.Auth.Services;
using Mehrak.Infrastructure.Character.Services;
using Mehrak.Infrastructure.Shared.Config;
using Mehrak.ServiceDefaults;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Client;
using OpenIddict.Client.WebIntegration;
using Yarp.ReverseProxy.Configuration;

namespace Mehrak.Dashboard;

public class Program
{
    internal static void ConfigureDiscordIssuerSupport(OpenIddictClientOptions options)
    {
        // OpenIddict 7.5 embeds Discord metadata from before its RFC 9207 rollout.
        // Amend it after provider configuration so the built-in issuer validation stays enabled.
        foreach (var registration in options.Registrations)
        {
            if (registration.ProviderType == OpenIddictClientWebIntegrationConstants.ProviderTypes.Discord &&
                registration.Configuration is { } configuration)
            {
                configuration.AuthorizationResponseIssParameterSupported = true;
            }
        }
    }

    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddServiceDefaults();

        if (builder.Environment.IsDevelopment())
        {
            Console.WriteLine("Development environment detected");
        }

        builder.AddSerilogOtlp("MehrakDashboard");

        builder.Services.Configure<S3StorageConfig>(builder.Configuration.GetSection("Storage"));
        builder.Services.Configure<UserPortraitStorageConfig>(builder.Configuration.GetSection("UserPortraitStorage"));
        builder.Services.Configure<AttachmentStorageConfig>(builder.Configuration.GetSection("AttachmentStorage"));
        builder.Services.Configure<AssetCleanupConfig>(builder.Configuration.GetSection("AssetCleanup"));

        builder.Services.Configure<RedisConfig>(options =>
        {
            options.ConnectionString = builder.Configuration.GetConnectionString("redis") ?? options.ConnectionString;
            options.InstanceName = builder.Configuration.GetValue<string>("Redis:InstanceName") ?? "Mehrak_";
        });
        builder.Services.Configure<PgConfig>(options =>
            options.ConnectionString = builder.Configuration.GetConnectionString("mehrakdb") ?? options.ConnectionString);

        // Auth services
        builder.Services.AddScoped<IDashboardAuthService, DashboardAuthService>();
        builder.Services.AddScoped<IDashboardUserService, DashboardUserService>();

        builder.Services.AddScoped<IDashboardProfileAuthenticationService, DashboardProfileAuthenticationService>();
        builder.Services.AddScoped<DashboardCookieEvents>();

        builder.Services.AddInfrastructureServices();
        builder.Services.AddAssetCleanup();
        builder.Services.AddDashboardInfrastructureHostedServices();
        builder.Services.AddSingleton<GameRoleApiService>();

        var mtls = MutualTlsIdentity.Load(builder.Configuration, MutualTlsUsage.Client);
        builder.Services.AddSingleton(mtls);

        builder.Services.AddHttpClient("Default").ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler
            {
                UseCookies = false
            }).ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30));

        builder.Services.AddPortraitStorageCleanup();

        var seaweedFilerBaseUrl = NormalizeAbsoluteUrl(
            builder.Configuration["SeaweedFiler:BaseUrl"] ??
                throw new ArgumentException("SeaweedFiler:BaseUrl cannot be empty."),
            "SeaweedFiler:BaseUrl");

        builder.Services.AddReverseProxy().LoadFromMemory(
            [
                new RouteConfig
                {
                    RouteId = "seaweed-filer-prefixed",
                    ClusterId = "seaweed-filer",
                    AuthorizationPolicy = "RequireSuperAdmin",
                    Match = new RouteMatch
                    {
                        Path = "/admin/seaweed-filer/{**catch-all}"
                    },
                    Transforms =
                    [
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["PathRemovePrefix"] = "/admin/seaweed-filer"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RequestHeaderRemove"] = "Authorization"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RequestHeaderRemove"] = "Cookie"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["ResponseHeaderRemove"] = "Set-Cookie"
                        }
                    ]
                },
                new RouteConfig
                {
                    RouteId = "seaweed-filer-fallback",
                    ClusterId = "seaweed-filer",
                    AuthorizationPolicy = "RequireSuperAdmin",
                    Order = 10000,
                    Match = new RouteMatch
                    {
                        Path = "/{**catch-all}"
                    },
                    Transforms =
                    [
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["PathPattern"] = "/{**catch-all}"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RequestHeaderRemove"] = "Authorization"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["RequestHeaderRemove"] = "Cookie"
                        },
                        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["ResponseHeaderRemove"] = "Set-Cookie"
                        }
                    ]
                }
            ],
            [
                new ClusterConfig
                {
                    ClusterId = "seaweed-filer",
                    Destinations = new Dictionary<string, DestinationConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["default"] = new DestinationConfig
                        {
                            Address = seaweedFilerBaseUrl
                        }
                    }
                }
            ]);

        var applicationAddress = MutualTlsIdentity.RequireHttpsAddress(builder.Configuration, "application");
        builder.Services.AddGrpcClient<ApplicationService.ApplicationServiceClient>(options =>
        {
            options.Address = applicationAddress;
        })
            .ConfigurePrimaryHttpMessageHandler(() =>
                mtls.CreateClientHandler(applicationAddress))
            .ConfigureChannel(options =>
            {
                options.HttpVersion = HttpVersion.Version20;
                options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            });

        var imageProcessorAddress = MutualTlsIdentity.RequireHttpsAddress(builder.Configuration, "image-processor");
        builder.Services.AddGrpcClient<ImageProcessorService.ImageProcessorServiceClient>(options =>
        {
            options.Address = imageProcessorAddress;
        })
            .ConfigurePrimaryHttpMessageHandler(() =>
                mtls.CreateClientHandler(imageProcessorAddress))
            .ConfigureChannel(options =>
            {
                options.HttpVersion = HttpVersion.Version20;
                options.HttpVersionPolicy = HttpVersionPolicy.RequestVersionExact;
            });

        builder.Services.AddSingleton<IImageClassificationService, ImageClassificationGrpcClient>();

        builder.Services.AddDashboardApplicationExecutor();

        var cookieDomain = new Uri(builder.Configuration["Dashboard:Origin"]
            ?? throw new ArgumentException("Dashboard:Origin cannot be empty.")).Host;

        builder.Services
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "mehrak.dashboard.auth";
                options.Cookie.Domain = cookieDomain;
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.SlidingExpiration = false;
                options.ExpireTimeSpan = TimeSpan.FromDays(7);
                options.EventsType = typeof(DashboardCookieEvents);
            });

        builder.Services.AddOpenIddict()
            .AddCore(options =>
            {
                options.UseEntityFrameworkCore()
                       .UseDbContext<DashboardAuthDbContext>();
            })
            .AddClient(options =>
            {
                options.AllowAuthorizationCodeFlow();

                if (builder.Environment.IsDevelopment())
                {
                    options.AddDevelopmentEncryptionCertificate()
                        .AddDevelopmentSigningCertificate();
                }
                else
                {
                    var encryptionCertPath = builder.Configuration["Dashboard:EncryptionCertificatePath"]
                        ?? "server-encryption-certificate.pem";
                    var encryptionKeyPath = builder.Configuration["Dashboard:EncryptionCertificateKeyPath"]
                        ?? "server-encryption-key.pem";
                    var signingCertPath = builder.Configuration["Dashboard:SigningCertificatePath"]
                        ?? "server-signing-certificate.pem";
                    var signingKeyPath = builder.Configuration["Dashboard:SigningCertificateKeyPath"]
                        ?? "server-signing-key.pem";

                    var encryptionCert = X509Certificate2.CreateFromPemFile(encryptionCertPath, encryptionKeyPath);
                    var signingCert = X509Certificate2.CreateFromPemFile(signingCertPath, signingKeyPath);

                    options
                        .AddEncryptionCertificate(encryptionCert)
                        .AddSigningCertificate(signingCert);
                }

                var aspnetcoreBuilder = options.UseAspNetCore()
                       .EnableRedirectionEndpointPassthrough()
                       .EnableStatusCodePagesIntegration();

                aspnetcoreBuilder.Configure(options =>
                {
                    options.CookieBuilder.Domain = cookieDomain;
                });

                if (builder.Environment.IsDevelopment())
                    aspnetcoreBuilder.DisableTransportSecurityRequirement();

                options.UseSystemNetHttp();

                options.UseWebProviders()
                       .AddDiscord(options =>
                       {
                           options.SetClientId(builder.Configuration["Discord:ClientId"] ?? throw new ArgumentException("Discord:ClientId cannot be empty."))
                                  .SetClientSecret(builder.Configuration["Discord:ClientSecret"] ?? throw new ArgumentException("Discord:ClientSecret cannot be empty."))
                                  .SetRedirectUri("/auth/callback");
                       });
            });

        builder.Services.PostConfigure<OpenIddictClientOptions>(ConfigureDiscordIssuerSupport);

        builder.Services.AddAuthorizationBuilder()
            .AddPolicy("RequireSuperAdmin", policy =>
                policy.RequireRole("superadmin"))
            .AddPolicy("RequireGameWrite", policy =>
                policy.RequireAssertion(ctx =>
                    ctx.User.IsInRole("superadmin") ||
                    ctx.User.HasClaim(c =>
                        c.Type == "perm" &&
                        c.Value.StartsWith("game_write:", StringComparison.OrdinalIgnoreCase))))
            .AddPolicy(GameAuthorization.Policy, policy =>
                policy.AddRequirements(new GameWriteRequirement()));

        builder.Services.AddSingleton<IAuthorizationHandler, GameWriteAuthorizationHandler>();

        if (builder.Environment.IsProduction())
        {
            builder.Services.Configure<ForwardedHeadersOptions>(
                options => ConfigureForwardedHeaders(options, builder.Configuration));
        }

        builder.Services.AddRateLimiter(ConfigureRateLimiter);

        builder.Services.AddHttpContextAccessor();

        builder.Services.AddControllers(ConfigureMvc);

        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(b =>
            {
                b.WithOrigins(builder.Configuration["Dashboard:Origin"] ?? throw new ArgumentException("Dashboard Origin cannot be empty"))
                    .AllowAnyHeader()
                    .AllowCredentials()
                    .AllowAnyMethod();
            });
        });

        var app = builder.Build();
        if (app.Environment.IsProduction() && IsProxyAllowlistEmpty(app.Configuration))
            app.Logger.LogWarning("Nginx:KnownProxy/KnownNetworks is empty: forwarded headers are ignored, so generated URLs may use http instead of https behind a TLS-terminating proxy. Set NGINX_KNOWN_PROXY to the proxy address.");
        await SeedRootUserIfNeeded(app);
        await ReleaseNoteSeedData.SeedReleaseNotesAsync(app);

        UseDashboardMiddleware(app);
        app.MapControllers();
        app.MapReverseProxy();
        app.MapDefaultEndpoints();

        await app.RunAsync();
    }

    internal static void ConfigureRateLimiter(RateLimiterOptions options)
    {
        options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

        options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
            RateLimitPartition.GetSlidingWindowLimiter(
                partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new SlidingWindowRateLimiterOptions
                {
                    PermitLimit = 100,
                    Window = TimeSpan.FromMinutes(1),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0,
                    SegmentsPerWindow = 10
                }));

        options.AddPolicy(LoginPolicyName, httpContext =>
            RateLimitPartition.GetFixedWindowLimiter(
                partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                factory: _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = 5,
                    Window = TimeSpan.FromMinutes(15),
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                    QueueLimit = 0
                }));
    }

    internal const string LoginPolicyName = "login";

    /// <summary>
    /// Only explicitly configured proxies may supply X-Forwarded-For/Proto. Anything else is ignored, so an untrusted
    /// peer cannot spoof the client IP used by rate limiting and login auditing. X-Forwarded-Proto from a trusted proxy
    /// still applies, preserving OAuth HTTPS behavior behind legitimate proxies. </summary>
    internal static void ConfigureForwardedHeaders(ForwardedHeadersOptions options, IConfiguration configuration)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        // Constrained depth: only the closest proxy hop is honored.
        options.ForwardLimit = 1;

        foreach (var entry in SplitProxyList(configuration["Nginx:KnownProxy"])
                     .Concat(SplitProxyList(configuration["Nginx:KnownNetworks"])))
        {
            if (IPAddress.TryParse(entry, out var proxy))
                options.KnownProxies.Add(proxy);
            else if (System.Net.IPNetwork.TryParse(entry, out var network))
                options.KnownIPNetworks.Add(network);
        }

        // An empty allowlist would trust every peer, so fall back to
        // loopback-only (the framework default) when nothing valid was
        // configured. Remote peers can then never spoof forwarded values;
        // operators must set Nginx:KnownProxy for their real proxies.
        if (options.KnownProxies.Count == 0 && options.KnownIPNetworks.Count == 0)
        {
            options.KnownProxies.Add(IPAddress.Loopback);
            options.KnownProxies.Add(IPAddress.IPv6Loopback);
        }
    }

    internal static bool IsProxyAllowlistEmpty(IConfiguration configuration) =>
        !SplitProxyList(configuration["Nginx:KnownProxy"])
            .Concat(SplitProxyList(configuration["Nginx:KnownNetworks"]))
            .Any();

    internal static IEnumerable<string> SplitProxyList(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return [];
        return value.Split(
            [',', ';', ' ', '\t', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// The IP rate limiter runs before authentication, so over-limit requests are rejected before any session or
    /// database work. Routing runs first so endpoint rate-limit policies also resolve. </summary>
    internal static void UseDashboardMiddleware(WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseRouting();
        app.UseCors();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
    }

    internal static void ConfigureMvc(MvcOptions options)
    {
        options.Conventions.Add(new LoginRateLimitConvention());
    }

    /// <summary>
    /// Pins the strict login policy onto the single action that completes a
    /// login (the OAuth callback, where the session is created) through
    /// selector endpoint metadata, without touching its source. The flow
    /// initiator and logout stay out of the login bucket: one login flow
    /// consumes exactly one permit, and logout never spends login budget.
    /// </summary>
    internal sealed class LoginRateLimitConvention : IActionModelConvention
    {
        public void Apply(ActionModel action)
        {
            if (action.Controller.ControllerType != typeof(Auth.AuthController))
                return;

            if (!string.Equals(action.ActionName, nameof(Auth.AuthController.DiscordCallback), StringComparison.Ordinal))
                return;

            foreach (var selector in action.Selectors)
            {
                if (!selector.EndpointMetadata.OfType<EnableRateLimitingAttribute>().Any())
                    selector.EndpointMetadata.Add(new EnableRateLimitingAttribute(LoginPolicyName));
            }
        }
    }

    private static async Task SeedRootUserIfNeeded(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DashboardAuthDbContext>();

        var adminDiscordId = app.Configuration["Dashboard:AdminDiscordId"];

        if (string.IsNullOrWhiteSpace(adminDiscordId) ||
            !long.TryParse(adminDiscordId, out var discordId))
        {
            throw new ArgumentException("Dashboard:AdminDiscordId must be set in configuration.");
        }

        var permissions = new[]
        {
            new DashboardPermission { DiscordId = discordId, Permission = "rootuser" },
            new DashboardPermission { DiscordId = discordId, Permission = "superadmin" }
        };

        foreach (var permission in permissions)
        {
            if (!await db.DashboardPermissions.AnyAsync(p => p.DiscordId == discordId && p.Permission == permission.Permission))
                db.DashboardPermissions.Add(permission);
        }

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Another instance likely inserted the same permissions concurrently
        }
    }

    private static string NormalizeAbsoluteUrl(string configuredValue, string key)
    {
        var trimmed = configuredValue.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
            throw new ArgumentException($"{key} must be a valid absolute URL.");

        var normalized = parsed.AbsoluteUri;
        return normalized.EndsWith('/') ? normalized : normalized + "/";
    }
}


