FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
WORKDIR /app

COPY --parents global.json NuGet.config Directory.Build.props Directory.Build.targets \
    Common/*/*.csproj Services/Mehrak.ServiceDefaults/*.csproj Services/Dashboard/*/*.csproj ./
RUN dotnet restore --runtime linux-x64 Services/Dashboard/Mehrak.Dashboard/Mehrak.Dashboard.csproj

COPY --parents .editorconfig Common Services/Mehrak.ServiceDefaults Services/Dashboard ./
ARG ASPNETCORE_ENVIRONMENT=Production
ARG VERSION=0.0.0

RUN --mount=type=secret,id=sixlabors-license,target=/app/sixlabors.lic,required=true \
    dotnet publish --no-restore Services/Dashboard/Mehrak.Dashboard/Mehrak.Dashboard.csproj \
    -c $([ "$ASPNETCORE_ENVIRONMENT" = "Development" ] && echo "Debug" || echo "Release" ) \
    -r linux-x64 \
    -p:Version=$VERSION \
    -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS dashboard
WORKDIR /app

COPY --from=build /app/out /app
ENTRYPOINT ["/app/Mehrak.Dashboard"]
