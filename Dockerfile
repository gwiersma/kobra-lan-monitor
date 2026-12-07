# The SDK stage always runs on the build machine's own architecture and cross-compiles for the
# target (amd64/arm64), so a multi-arch build doesn't have to run the .NET compiler under QEMU.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY KobraLanMonitor.csproj .
RUN dotnet restore -a $TARGETARCH
COPY . .
RUN dotnet publish -c Release -a $TARGETARCH --self-contained false -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime

# ffmpeg powers the camera stream (onboard and RTSP); curl is only used by the healthcheck.
# The upgrade pulls in security fixes released after the base image was built.
RUN apt-get update \
    && apt-get upgrade -y \
    && apt-get install -y --no-install-recommends ffmpeg curl \
    && rm -rf /var/lib/apt/lists/*

WORKDIR /app
COPY --from=build /app .

# Settings (and later the print queue) live in /app/data, which is the mounted volume.
# HttpPort keeps the app's own default (8899) so the docs and the container agree.
ENV KOBRA_LAN_MONITOR_DATA_DIR=/app/data \
    FfmpegPath=/usr/bin/ffmpeg \
    HttpPort=8899

# /run/kobra-slicer holds the slicer token that Docker Compose shares with the slicer sidecar (#55).
RUN mkdir -p /app/data /run/kobra-slicer && chown -R $APP_UID /app/data /run/kobra-slicer
USER $APP_UID

VOLUME /app/data
EXPOSE 8899

HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS http://localhost:8899/healthz || exit 1

ENTRYPOINT ["dotnet", "KobraLanMonitor.dll"]
