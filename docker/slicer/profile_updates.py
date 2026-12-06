"""Check the bundle inside newer packages from the official Anycubic APT index."""

import hashlib
import json
import re
import subprocess
import tarfile
import tempfile
import time
from pathlib import Path
from urllib.request import urlopen


def newer(candidate, installed):
    return subprocess.run(
        ["dpkg", "--compare-versions", candidate, "gt", installed],
        check=False,
    ).returncode == 0


def latest_package(index):
    latest = None
    for stanza in index.split("\n\n"):
        fields = dict(line.split(": ", 1) for line in stanza.splitlines()
                      if line and not line[0].isspace() and ": " in line)
        if fields.get("Package") != "anycubicslicernext" or fields.get("Architecture") != "amd64":
            continue
        if not latest or newer(fields["Version"], latest["Version"]):
            latest = fields
    return latest


def bundle_version(repo, package, manifest):
    if not re.fullmatch(r"pool/[A-Za-z0-9_./+\-]+\.deb", package["Filename"]):
        raise ValueError("Invalid Anycubic package path")
    size = int(package["Size"])
    if not 0 < size <= 512 * 1024 * 1024:
        raise ValueError("Unexpected Anycubic package size")

    with tempfile.TemporaryDirectory(prefix="profile-check-") as work:
        deb = Path(work) / "slicer.deb"
        checksum = hashlib.sha256()
        with urlopen(f'{repo}/{package["Filename"]}', timeout=20) as response, deb.open("wb") as file:
            remaining = size
            deadline = time.monotonic() + 300
            while remaining and time.monotonic() < deadline:
                chunk = response.read(min(remaining, 1024 * 1024))
                if not chunk:
                    break
                checksum.update(chunk)
                file.write(chunk)
                remaining -= len(chunk)
            if remaining or response.read(1) or checksum.hexdigest() != package["SHA256"]:
                raise ValueError("Anycubic package size or checksum mismatch")

        with subprocess.Popen(["dpkg-deb", "--fsys-tarfile", deb], stdout=subprocess.PIPE) as archive:
            try:
                with tarfile.open(fileobj=archive.stdout, mode="r|*") as entries:
                    for member in entries:
                        if member.name.removeprefix("./") == manifest and member.isfile() and member.size <= 1024 * 1024:
                            with entries.extractfile(member) as file:
                                version = json.load(file)["version"]
                            if not isinstance(version, str) or not re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", version):
                                raise ValueError("Invalid Anycubic profile bundle version")
                            return version
                raise ValueError("No Anycubic profile manifest in the package")
            finally:
                # The manifest is all we need from the archive.
                archive.kill()


def check_updates(repo, installed_package, installed_checksum, installed_bundle, manifest, interval, publish):
    checked = None
    while True:
        try:
            with urlopen(f"{repo}/dists/noble/main/binary-amd64/Packages", timeout=10) as response:
                index = response.read(1024 * 1024 + 1)
            if len(index) > 1024 * 1024:
                raise ValueError("Unexpected Anycubic package index size")
            package = latest_package(index.decode())
            if not package:
                raise ValueError("No Anycubic Slicer Next entry in the package index")
            if package["SHA256"] == installed_checksum or newer(installed_package, package["Version"]):
                checked = None
                publish(None)
            elif checked != package["SHA256"]:
                version = bundle_version(repo, package, manifest)
                update = (package["Version"], version) if newer(version, installed_bundle) else None
                publish(update)
                checked = package["SHA256"]
        except (OSError, ValueError, KeyError, tarfile.TarError) as error:
            print(f"Anycubic profile update check failed: {error}", flush=True)
        time.sleep(interval)
