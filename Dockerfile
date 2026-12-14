# The SDK stage always runs on the build machine's own architecture and cross-compiles for the
# target (amd64/arm64), so a multi-arch build doesn't have to run the .NET compiler under QEMU.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY KobraLanMonitor.csproj .
RUN dotnet restore -a $TARGETARCH --os linux-musl
COPY . .
RUN dotnet publish -c Release -a $TARGETARCH --os linux-musl --self-contained false -o /app --no-restore

# Alpine rather than the default Ubuntu image: Ubuntu 24.04 ships ffmpeg 6.1, which carries hundreds of
# known vulnerabilities without a fixed package, while Alpine follows current ffmpeg releases.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime

# ffmpeg powers the camera stream (onboard and RTSP) and the plate check; curl is only used by the
# healthcheck. ICU and tzdata give the same culture and time zone behaviour as the Ubuntu image had.
# The upgrade pulls in security fixes released after the base image was built.
RUN apk upgrade --no-cache \
    && apk add --no-cache ffmpeg curl icu-libs icu-data-full tzdata
ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false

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
