# Headless OrcaSlicer for slicing in a container, for amd64 and arm64.
#
# - The official OrcaSlicer AppImage for the target architecture is downloaded from its GitHub release
#   and checked against the SHA-256 GitHub lists for that release asset. It's unpacked without running
#   it (an AppImage is an ELF runtime plus a squashfs image).
# - OrcaSlicer 2.5 ships its profiles as a binary cache, so the Anycubic profiles come as JSON from the
#   OrcaSlicer source at the release's commit (git checks the content against the commit hash).
#
# Build:  docker build -t kobra-slicer -f docker/slicer/Dockerfile .
# Other release: pass ORCA_VERSION, ORCA_COMMIT and both ORCA_SHA256_* (`python3 docker/slicer/orca_updates.py`
# prints them for the newest release).
FROM ubuntu:24.04

ARG TARGETARCH
ARG ORCA_VERSION=2.5.3
ARG ORCA_COMMIT=40c05129f566f3aef354ef4f9a6b3761fc678365
ARG ORCA_SHA256_AMD64=9f267beb0d6264d0326c888616d2a5a81461acb847de1c44a5a3178b3049b89a
ARG ORCA_SHA256_ARM64=c81ccb6553e92d138d3a67e887029cf82f7f68c44df7a6c9fea9eb0675f53810

LABEL org.opencontainers.image.source="https://github.com/gwiersma/kobra-lan-monitor" \
      org.opencontainers.image.licenses="AGPL-3.0-only AND MIT" \
      org.opencontainers.image.version="${ORCA_VERSION}" \
      org.opencontainers.image.title="Kobra LAN Monitor slicer" \
      org.opencontainers.image.description="Headless OrcaSlicer for the Kobra LAN Monitor print queue"

ENV DEBIAN_FRONTEND=noninteractive LC_ALL=C.UTF-8

COPY docker/slicer/appimage_offset.py /tmp/appimage_offset.py

RUN set -eux; \
    apt-get update; \
    # Security fixes released after the base image was built.
    apt-get upgrade -y; \
    # The OrcaSlicer binary links GTK, WebKit and OpenGL even on the command line, so these are needed
    # although nothing is ever shown. gmsh turns STEP models into meshes.
    apt-get install -y --no-install-recommends ca-certificates python3 gmsh \
        libgtk-3-0t64 libwebkit2gtk-4.1-0 libopengl0 libgl1 libegl1 libglx0 libsm6 libice6 libsecret-1-0 \
        libgstreamer1.0-0 libgstreamer-plugins-base1.0-0 libsoup-3.0-0 libwayland-egl1 libdbus-1-3 \
        libmspack0 libxkbcommon0 libdrm2; \
    build_deps="curl git squashfs-tools"; \
    apt-get install -y --no-install-recommends $build_deps; \
    case "$TARGETARCH" in \
        amd64) asset="OrcaSlicer_Linux_AppImage_Ubuntu2404_V${ORCA_VERSION}.AppImage"; sha256="$ORCA_SHA256_AMD64" ;; \
        arm64) asset="OrcaSlicer_Linux_AppImage_Ubuntu2404_aarch64_V${ORCA_VERSION}.AppImage"; sha256="$ORCA_SHA256_ARM64" ;; \
        *) echo "OrcaSlicer has no Linux build for $TARGETARCH" >&2; exit 1 ;; \
    esac; \
    curl -fL -o /tmp/orca.AppImage "https://github.com/OrcaSlicer/OrcaSlicer/releases/download/v${ORCA_VERSION}/${asset}"; \
    echo "$sha256  /tmp/orca.AppImage" | sha256sum -c -; \
    unsquashfs -q -o "$(python3 /tmp/appimage_offset.py /tmp/orca.AppImage)" -d /opt/orca /tmp/orca.AppImage; \
    test -x /opt/orca/bin/orca-slicer; \
    # The AppImage bundles pip and uv for installing plugins; slicing on the command line uses neither,
    # and both ship with known vulnerabilities.
    rm -rf /opt/orca/resources/tools/uv /opt/orca/lib/python/lib/python3.12/site-packages/pip \
        /opt/orca/lib/python/lib/python3.12/site-packages/pip-*.dist-info /opt/orca/lib/python/bin/pip*; \
    git init -q /tmp/orca-src; \
    cd /tmp/orca-src; \
    git remote add origin https://github.com/OrcaSlicer/OrcaSlicer.git; \
    git sparse-checkout set --no-cone /LICENSE.txt 'resources/profiles/Anycubic.json' 'resources/profiles/Anycubic/**/*.json'; \
    git fetch -q --depth 1 --filter=blob:none origin "$ORCA_COMMIT"; \
    git checkout -q FETCH_HEAD; \
    test "$(git rev-parse HEAD)" = "$ORCA_COMMIT"; \
    mkdir -p /opt/orca-profiles; \
    cp -r resources/profiles/Anycubic.json resources/profiles/Anycubic /opt/orca-profiles/; \
    mkdir -p /usr/share/doc/kobra-slicer; \
    cp LICENSE.txt /usr/share/doc/kobra-slicer/OrcaSlicer-LICENSE.txt; \
    cd /; \
    echo "$ORCA_VERSION" > /etc/orca-slicer-version; \
    echo "$ORCA_COMMIT" > /etc/orca-slicer-commit; \
    apt-get purge -y --auto-remove $build_deps; \
    rm -rf /tmp/orca.AppImage /tmp/orca-src /tmp/appimage_offset.py /var/lib/apt/lists/*; \
    useradd -m -u 1654 slicer

WORKDIR /opt/kobra-slicer
COPY LICENSE docker/slicer/NOTICE /usr/share/doc/kobra-slicer/
RUN sed -i "s/@ORCA_VERSION@/$(cat /etc/orca-slicer-version)/; s/@ORCA_COMMIT@/$(cat /etc/orca-slicer-commit)/" \
        /usr/share/doc/kobra-slicer/NOTICE
COPY tools/flatten_slicer_profiles.py docker/slicer/server.py docker/slicer/orca_updates.py docker/slicer/check_profiles.py ./
RUN python3 flatten_slicer_profiles.py /opt/orca-profiles/Anycubic profiles \
    "Anycubic Kobra 3 Max 0.4 nozzle" \
    "0.20mm Standard @Anycubic Kobra 3 Max 0.4 nozzle" \
    "Anycubic PLA @Anycubic Kobra 3 Max 0.4 nozzle"

# Our flattened profiles must slice like OrcaSlicer's own preset resolution, and only printers that
# slice are offered (verified-machines.json).
RUN --network=none python3 check_profiles.py verified-machines.json

USER slicer
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD python3 -c "import os, urllib.request; h = os.getenv('SLICER_BIND', '0.0.0.0'); h = '127.0.0.1' if h == '0.0.0.0' else h; urllib.request.urlopen(f'http://{h}:8080/healthz', timeout=4)"
ENTRYPOINT ["python3", "-u", "/opt/kobra-slicer/server.py"]
