using System.Net;
using Mehrak.Application;
using Mehrak.Application.Shared.Abstractions;
using Mehrak.Application.Shared.Models;
using Mehrak.Application.Shared.Services;
using Mehrak.GameApi;
using Mehrak.Infrastructure;
using Mehrak.Infrastructure.Shared.Config;
using Mehrak.Infrastructure.Shared.Storage;
using Mehrak.ServiceDefaults;
using Proto = Mehrak.Domain.Protobuf;

public class Program
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddServiceDefaults();
        builder.Services.AddOpenTelemetry()
            .WithMetrics(m => m.AddMeter("MehrakApplication"))
            .WithTracing(t => t
                .AddSource(ApplicationTelemetry.ActivitySourceName)
                .AddExpectedDependencyNormalization());

        if (builder.Environment.IsDevelopment())
        {
            Console.WriteLine("Development environment detected");
        }

        builder.AddSerilogOtlp("MehrakApplication");

        var mtls = MutualTlsIdentity.Load(builder.Configuration, MutualTlsUsage.Client | MutualTlsUsage.Server);
        var mtlsServer = MutualTlsServerOptions.Load(builder.Configuration);
        builder.Services.AddSingleton(mtls);
        builder.WebHost.UseMutualTlsServer(mtls, mtlsServer, MutualTlsListener.Application);

        builder.Services.Configure<S3StorageConfig>(builder.Configuration.GetSection("Storage"));
        builder.Services.Configure<RedisConfig>(options =>
        {
            options.ConnectionString = builder.Configuration.GetConnectionString("redis") ?? options.ConnectionString;
            options.InstanceName = builder.Configuration.GetValue<string>("Redis:InstanceName") ?? "Mehrak_";
        });
        builder.Services.Configure<PgConfig>(options =>
            options.ConnectionString = builder.Configuration.GetConnectionString("mehrakdb") ?? options.ConnectionString);
        builder.Services.Configure<CommandDispatcherConfig>(builder.Configuration.GetSection("CommandDispatcher"));

        builder.Services.AddHttpClient("Default").ConfigurePrimaryHttpMessageHandler(() =>
            new HttpClientHandler
            {
                UseCookies = false
            }).ConfigureHttpClient(client => client.Timeout = TimeSpan.FromSeconds(30));

        builder.Services.AddHostedService<AssetInitializationService>();

        // Add services to the container.
        builder.Services.AddGrpc();
        builder.Services.AddGameApiServices();
        builder.Services.Configure<AttachmentStorageConfig>(builder.Configuration.GetSection("AttachmentStorage"));
        builder.Services.AddInfrastructureServices();
        builder.Services.AddApplicationInfrastructureHostedServices();
        builder.Services.AddHostedService<AttachmentExpirationBackgroundService>();
        builder.Services.AddApplicationServices();

        var imageProcessorAddress = MutualTlsIdentity.RequireHttpsAddress(builder.Configuration, "image-processor");
        builder.Services.AddGrpcClient<Proto.ImageProcessorService.ImageProcessorServiceClient>(options =>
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

        builder.Services.AddSingleton<CommandDispatcher>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CommandDispatcher>());

        builder.Services.AddSingleton<IApplicationMetrics, ApplicationMetricsService>();

        var app = builder.Build();

        app.UseMutualTlsHealthIsolation(mtlsServer);
        app.MapDefaultEndpoints();

        // Configure the HTTP request pipeline.
        app.MapGrpcService<GrpcApplicationService>();
        app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client.");

        await app.RunAsync();
    }
}
