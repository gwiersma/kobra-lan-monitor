# Headless Anycubic Slicer Next (the official Ubuntu 24.04 .deb) for slicing in a container.
# The .deb comes from Anycubic's own apt repository at build time and is verified against the
# SHA256 in that repository's package index (same approach as gwiersma/anycubic-slicer-flatpak).
# It also ships the official Anycubic printer/process/filament profiles in
# /usr/share/AnycubicSlicerNext/resources/profiles/Anycubic.
#
# amd64 only: Anycubic publishes no arm64 build.
#
# Build:  docker build -t kobra-slicer -f docker/slicer/Dockerfile .
# Pin:    --build-arg SLICER_VERSION=2.0.0.7 (default: tested version)
FROM ubuntu:24.04

ARG ANYCUBIC_REPO=https://cdn-platform-slicer.anycubicloud.com/prod
ARG SLICER_VERSION=2.0.0.7

LABEL org.opencontainers.image.source="https://github.com/gwiersma/kobra-lan-monitor" \
      org.opencontainers.image.licenses="AGPL-3.0-only AND MIT" \
      org.opencontainers.image.version="${SLICER_VERSION}" \
      org.opencontainers.image.title="Kobra LAN Monitor slicer" \
      org.opencontainers.image.description="Headless Anycubic Slicer Next for the Kobra LAN Monitor print queue (amd64)"

ENV DEBIAN_FRONTEND=noninteractive LC_ALL=C.UTF-8

RUN set -eux; \
    apt-get update; \
    # Security fixes released after the base image was built.
    apt-get upgrade -y; \
    apt-get install -y --no-install-recommends ca-certificates curl gmsh python3; \
    curl -fsSL "$ANYCUBIC_REPO/dists/noble/main/binary-amd64/Packages" > /tmp/Packages; \
    # One stanza per version; pick the requested one, or the last (newest) one.
    awk -v want="$SLICER_VERSION" 'BEGIN{RS=""} /Package: anycubicslicernext/ { if (want == "" || index($0, "Version: 1:" want "\n") || index($0, "Version: " want "\n")) last=$0 } END{print last}' /tmp/Packages > /tmp/pkg; \
    filename=$(sed -n 's/^Filename: //p' /tmp/pkg); \
    sha256=$(sed -n 's/^SHA256: //p' /tmp/pkg); \
    test -n "$filename" && test -n "$sha256"; \
    curl -fL -o /tmp/slicer.deb "$ANYCUBIC_REPO/$filename"; \
    echo "$sha256  /tmp/slicer.deb" | sha256sum -c -; \
    apt-get install -y --no-install-recommends /tmp/slicer.deb; \
    sed -n 's/^Version: //p' /tmp/pkg > /etc/anycubic-slicer-version; \
    sed -n 's/^SHA256: //p' /tmp/pkg > /etc/anycubic-slicer-sha256; \
    rm -rf /tmp/slicer.deb /tmp/Packages /tmp/pkg /var/lib/apt/lists/*; \
    useradd -m -u 1654 slicer

WORKDIR /opt/kobra-slicer
COPY LICENSE docker/slicer/NOTICE /usr/share/doc/kobra-slicer/
RUN sed -i "s/@PACKAGE_VERSION@/$(cat /etc/anycubic-slicer-version)/" /usr/share/doc/kobra-slicer/NOTICE
COPY tools/flatten_slicer_profiles.py docker/slicer/server.py docker/slicer/profile_updates.py ./
RUN python3 flatten_slicer_profiles.py /usr/share/AnycubicSlicerNext/resources/profiles/Anycubic profiles \
    "Anycubic Kobra 3 Max 0.4 nozzle" \
    "0.20mm Standard @Anycubic Kobra 3 Max 0.4 nozzle" \
    "Anycubic PLA @Anycubic Kobra 3 Max 0.4 nozzle"

USER slicer
# Our flattened profiles must give the same slice settings as Slicer Next's own preset resolution.
COPY docker/slicer/check_flattening.py /tmp/check_flattening.py
RUN --network=none PYTHONPATH=/opt/kobra-slicer python3 /tmp/check_flattening.py
ENTRYPOINT ["python3", "-u", "/opt/kobra-slicer/server.py"]
