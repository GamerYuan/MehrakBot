ARG BASE_IMAGE_TAG=dotnet11-opencv-4.13.0-ocvsharp-4.13.0.20260627
FROM ghcr.io/gameryuan/mehrakbot/mehrak-app-base:${BASE_IMAGE_TAG} AS build
WORKDIR /app

COPY --parents global.json NuGet.config Directory.Build.props Directory.Build.targets \
    Common/*/*.csproj Services/Mehrak.ServiceDefaults/*.csproj Services/ImageProcessor/*/*.csproj ./
RUN dotnet restore --runtime linux-x64 Services/ImageProcessor/Mehrak.ImageProcessor/Mehrak.ImageProcessor.csproj

COPY --parents .editorconfig Common Services/Mehrak.ServiceDefaults Services/ImageProcessor ./
ARG ASPNETCORE_ENVIRONMENT=Production
ARG VERSION=0.0.0

RUN dotnet publish --no-restore Services/ImageProcessor/Mehrak.ImageProcessor/Mehrak.ImageProcessor.csproj \
    -c $([ "$ASPNETCORE_ENVIRONMENT" = "Development" ] && echo "Debug" || echo "Release" ) \
    -r linux-x64 \
    -p:Version=$VERSION \
    -o /app/out

FROM mcr.microsoft.com/dotnet/aspnet:11.0-resolute AS app
WORKDIR /app

COPY --from=build /artifacts/opencv-runtime-packages.txt /tmp/opencv-runtime-packages.txt
RUN apt-get update \
    && xargs -r apt-get install -y --no-install-recommends < /tmp/opencv-runtime-packages.txt \
    && rm -rf /var/lib/apt/lists/* /tmp/opencv-runtime-packages.txt

COPY --from=build /app/out /app
COPY --from=build /artifacts/libOpenCvSharpExtern.so /app/
RUN set -eu; \
    for library in /app/libOpenCvSharpExtern.so /app/libonnxruntime.so; do \
      dependencies="$(ldd "$library")"; \
      printf '%s\n' "$dependencies"; \
      if printf '%s\n' "$dependencies" | grep -F 'not found'; then exit 1; fi; \
    done
COPY Assets /app/Assets

ENTRYPOINT ["/app/Mehrak.ImageProcessor"]
