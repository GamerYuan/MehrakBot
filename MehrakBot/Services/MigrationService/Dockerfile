FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
WORKDIR /app

COPY --parents global.json NuGet.config Directory.Build.props Directory.Build.targets \
    Common/*/*.csproj Services/Mehrak.ServiceDefaults/*.csproj Services/MigrationService/*/*.csproj ./
RUN dotnet restore --runtime linux-x64 Services/MigrationService/Mehrak.MigrationService/Mehrak.MigrationService.csproj

COPY --parents .editorconfig Common Services/Mehrak.ServiceDefaults Services/MigrationService ./
ARG DOTNET_ENVIRONMENT=Production
ARG VERSION=0.0.0

RUN dotnet publish --no-restore Services/MigrationService/Mehrak.MigrationService/Mehrak.MigrationService.csproj \
    -c $([ "$DOTNET_ENVIRONMENT" = "Development" ] && echo "Debug" || echo "Release" ) \
    -r linux-x64 \
    -p:Version=$VERSION \
    -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS migration
WORKDIR /app

COPY --from=build /app/out /app
ENTRYPOINT ["/app/Mehrak.MigrationService"]
