using System.Globalization;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

public static class AppHostProgram
{
    public static void Main(string[] args)
    {
        CreateBuilder(args).Build().Run();
    }

    public static IDistributedApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = DistributedApplication.CreateBuilder(args);

        // --- Secrets / Parameters ---
        var postgresPassword = builder.AddParameter("postgres-password", secret: true);
        var redisPassword = builder.AddParameter("redis-password", secret: true);
        var discordToken = builder.AddParameter("discord-token", secret: true);
        var seaweedSecretKey = builder.AddParameter("seaweed-secret-key", secret: true);
        var clickhouseUser = builder.AddParameter("clickhouse-user");
        var clickhousePassword = builder.AddParameter("clickhouse-password", secret: true);
        var dashboardAdminDiscordId = builder.AddParameter("dashboard-admin-discord-id");
        var dashboardOrigin = builder.AddParameter("dashboard-origin");

        var repositoryRoot = Path.GetFullPath(Path.Combine(builder.AppHostDirectory, "..", ".."));
        var mtlsDirectory = Path.GetFullPath(
            builder.Configuration["Mtls:Directory"] ?? "MehrakBot/certificates/mtls", repositoryRoot);
        var mtlsPassword = builder.Configuration["Mtls:CertificatePassword"];

        void AddMtls(
            IResourceBuilder<ProjectResource> resource,
            string certificateName,
            int? listenPort = null,
            int? healthPort = null)
        {
            resource
                .WithEnvironment("Mtls__CertificatePath", Path.Combine(mtlsDirectory, $"{certificateName}.p12"))
                .WithEnvironment("Mtls__CaCertificatePath", Path.Combine(mtlsDirectory, "ca.pem"));

            if (!string.IsNullOrEmpty(mtlsPassword))
                resource.WithEnvironment("Mtls__CertificatePassword", mtlsPassword);

            if (listenPort is null)
                return;

            resource
                .WithEnvironment("Mtls__Server__ListenPort", listenPort.Value.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment("Mtls__Server__HealthPort", healthPort!.Value.ToString(CultureInfo.InvariantCulture));
        }

        // --- Infrastructure ---

        var mehrakdb = builder.AddPostgres("postgres", password: postgresPassword)
            .WithLifetime(ContainerLifetime.Session)
            .WithDataVolume()
            .AddDatabase("mehrakdb", databaseName: "mehrak_dev");

        var redis = builder.AddRedis("redis", password: redisPassword)
            .WithDataVolume()
            .WithLifetime(ContainerLifetime.Session);

        // SeaweedFS cluster
        var seaweedMaster = builder.AddContainer("seaweed-master", "chrislusf/seaweedfs", "4.13")
            .WithArgs("master", "-mdir=/data", "-ip=seaweed-master", "-ip.bind=0.0.0.0")
            .WithVolume("seaweed-master", "/data")
            .WithEndpoint(port: 9333, targetPort: 9333, name: "master-http")
            .WithEndpoint(port: 19333, targetPort: 19333, name: "master-grpc")
            .WithLifetime(ContainerLifetime.Session);

        var seaweedVolume = builder.AddContainer("seaweed-volume", "chrislusf/seaweedfs", "4.13")
            .WithArgs("volume", "-mserver=seaweed-master:9333", "-dir=/data", "-ip=seaweed-volume", "-preStopSeconds=1")
            .WithVolume("seaweed-volume", "/data")
            .WithEndpoint(port: 8080, targetPort: 8080, name: "volume-http")
            .WithEndpoint(port: 18080, targetPort: 18080, name: "volume-grpc")
            .WithLifetime(ContainerLifetime.Session)
            .WaitFor(seaweedMaster);

        var seaweedFiler = builder.AddContainer("seaweed-filer", "chrislusf/seaweedfs", "4.13")
            .WithArgs("filer", "-master=seaweed-master:9333", "-ip=seaweed-filer")
            .WithVolume("seaweed-filer", "/data")
            .WithEndpoint(port: 8888, targetPort: 8888, name: "filer-http")
            .WithEndpoint(port: 18888, targetPort: 18888, name: "filer-grpc")
            .WithLifetime(ContainerLifetime.Session)
            .WaitFor(seaweedMaster)
            .WaitFor(seaweedVolume);

        var seaweedS3 = builder.AddContainer("seaweed-s3", "chrislusf/seaweedfs", "4.13")
            .WithArgs("s3", "-filer=seaweed-filer:8888", "-ip.bind=0.0.0.0", "-port=8333", "-config=/etc/seaweedfs/s3.json")
            .WithEndpoint(port: 8333, targetPort: 8333, name: "s3", isProxied: false)
            .WithLifetime(ContainerLifetime.Session)
            .WithBindMount(Path.Combine(repositoryRoot, "seaweed-s3", "s3.json"), "/etc/seaweedfs/s3.json", isReadOnly: true)
            .WaitFor(seaweedFiler);

        // ClickHouse
        var clickhouse = builder.AddContainer("clickhouse", "clickhouse/clickhouse-server", "26.2")
            .WithLifetime(ContainerLifetime.Session)
            .WithEnvironment("CLICKHOUSE_USER", clickhouseUser)
            .WithEnvironment("CLICKHOUSE_PASSWORD", clickhousePassword)
            .WithEnvironment("CLICKHOUSE_DEFAULT_ACCESS_MANAGEMENT", "1")
            .WithEndpoint(port: 8123, targetPort: 8123, name: "http")
            .WithEndpoint(port: 9000, targetPort: 9000, name: "native");

        // --- Application Services ---

        var migrationService = builder.AddProject<Projects.Mehrak_MigrationService>("migration-service")
            .WithReference(mehrakdb)
            .WithReference(redis)
            .WaitFor(mehrakdb)
            .WaitFor(redis);

        var imageProcessor = builder.AddProject<Projects.Mehrak_ImageProcessor>("image-processor", launchProfileName: "Mehrak.ImageProcessor")
            .WithHttpEndpoint(port: 13001, targetPort: 13001, name: "health", isProxied: false)
            .WaitFor(seaweedS3);
        AddMtls(imageProcessor, "image-processor", listenPort: 13000, healthPort: 13001);

        var application = builder.AddProject<Projects.Mehrak_Application>("application", launchProfileName: "Mehrak.Application")
            .WithHttpEndpoint(port: 12001, targetPort: 12001, name: "health", isProxied: false)
            .WithReference(mehrakdb)
            .WithReference(redis)
            .WithEnvironment("Storage__ServiceURL", "http://localhost:8333")
            .WithEnvironment("Storage__SecretKey", seaweedSecretKey)
            .WithEnvironment("ConnectionStrings__image-processor", "https://localhost:13000")
            .WaitFor(mehrakdb)
            .WaitFor(redis)
            .WaitFor(seaweedS3)
            .WaitFor(imageProcessor)
            .WaitForCompletion(migrationService);
        AddMtls(application, "application", listenPort: 12000, healthPort: 12001);

        var bot = builder.AddProject<Projects.Mehrak_Bot>("bot")
            .WithReference(mehrakdb)
            .WithReference(redis)
            .WithEnvironment("Discord__Token", discordToken)
            .WithEnvironment("Storage__ServiceURL", "http://localhost:8333")
            .WithEnvironment("Storage__SecretKey", seaweedSecretKey)
            .WithEnvironment("ClickHouse__Host", "localhost")
            .WithEnvironment("ClickHouse__Username", clickhouseUser)
            .WithEnvironment("ClickHouse__Password", clickhousePassword)
            .WithEnvironment("ConnectionStrings__application", "https://localhost:12000")
            .WaitFor(mehrakdb)
            .WaitFor(redis)
            .WaitFor(application)
            .WaitForCompletion(migrationService);
        AddMtls(bot, "bot");

        var dashboard = builder.AddProject<Projects.Mehrak_Dashboard>("dashboard", launchProfileName: "Mehrak.Dashboard")
            .WithHttpEndpoint(port: 5000, targetPort: 5000, isProxied: false)
            .WithReference(mehrakdb)
            .WithReference(redis)
            .WithEnvironment("Storage__ServiceURL", "http://localhost:8333")
            .WithEnvironment("Storage__SecretKey", seaweedSecretKey)
            .WithEnvironment("AssetCleanup__BackupBucket", "mehrak-asset-backups")
            .WithEnvironment("AssetCleanup__BackupPrefix", "asset-cleanup")
            .WithEnvironment("SeaweedFiler__BaseUrl", "http://localhost:8888")
            .WithEnvironment("Dashboard__AdminDiscordId", dashboardAdminDiscordId)
            .WithEnvironment("Dashboard__Origin", dashboardOrigin)
            .WithEnvironment("ConnectionStrings__application", "https://localhost:12000")
            .WithEnvironment("ConnectionStrings__image-processor", "https://localhost:13000")
            .WaitFor(mehrakdb)
            .WaitFor(redis)
            .WaitFor(application)
            .WaitFor(imageProcessor)
            .WaitForCompletion(migrationService);
        AddMtls(dashboard, "dashboard");

        return builder;
    }
}
