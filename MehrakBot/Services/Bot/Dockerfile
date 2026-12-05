FROM mcr.microsoft.com/dotnet/sdk:11.0-resolute AS build
WORKDIR /app

COPY . .

ARG DOTNET_ENVIRONMENT=Production
ARG VERSION=0.0.0

RUN dotnet restore --runtime linux-x64 Services/Bot/Mehrak.Bot/Mehrak.Bot.csproj
RUN dotnet publish Services/Bot/Mehrak.Bot/Mehrak.Bot.csproj \
    -c $([ "$DOTNET_ENVIRONMENT" = "Development" ] && echo "Debug" || echo "Release" ) \
    -r linux-x64 \
    -p:Version=$VERSION \
    -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS bot
WORKDIR /app

COPY --from=build /app/out /app
ENTRYPOINT ["/app/Mehrak.Bot"]
