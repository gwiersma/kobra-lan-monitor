"""Checks OrcaSlicer's GitHub releases for a newer version than the one in the image.

The sidecar runs check_updates() in the background and reports a newer release (and the Anycubic
profile bundle version in it) on /healthz. CI runs this file to get the build arguments for a newer
release: the version, the release's commit and the SHA-256 of each architecture's AppImage, all
read from GitHub's release data, so the image build can verify what it downloads.
"""

import json
import re
import time
from urllib.request import Request, urlopen

REPO = "OrcaSlicer/OrcaSlicer"
API = f"https://api.github.com/repos/{REPO}"
RAW = f"https://raw.githubusercontent.com/{REPO}"
ASSETS = {
    "amd64": "OrcaSlicer_Linux_AppImage_Ubuntu2404_V{version}.AppImage",
    "arm64": "OrcaSlicer_Linux_AppImage_Ubuntu2404_aarch64_V{version}.AppImage",
}


def parse_version(text):
    """"2.5.3" -> (2, 5, 3). Pre-releases and odd tags aren't versions."""
    match = re.fullmatch(r"v?([0-9]+(?:\.[0-9]+){1,3})", text or "")
    if not match:
        raise ValueError(f"Not an OrcaSlicer release version: {str(text)[:40]!r}")
    return tuple(int(part) for part in match.group(1).split("."))


def newer(candidate, installed):
    return parse_version(candidate) > parse_version(installed)


def _get_json(url, limit=4 * 1024 * 1024):
    request = Request(url, headers={"Accept": "application/vnd.github+json", "User-Agent": "kobra-lan-monitor-slicer"})
    with urlopen(request, timeout=15) as response:
        body = response.read(limit + 1)
    if len(body) > limit:
        raise ValueError(f"Unexpected response size from {url}")
    return json.loads(body)


def latest_release():
    """The newest full release: {"version", "commit", "sha256": {arch: hex}}."""
    release = _get_json(f"{API}/releases/latest")
    if release.get("draft") or release.get("prerelease"):
        raise ValueError("The latest OrcaSlicer release is a pre-release")
    version = ".".join(str(part) for part in parse_version(release.get("tag_name")))
    sha256 = {}
    for arch, pattern in ASSETS.items():
        name = pattern.format(version=version)
        asset = next((item for item in release.get("assets") or [] if item.get("name") == name), None)
        digest = (asset or {}).get("digest") or ""
        if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
            raise ValueError(f"No checksummed {arch} AppImage in OrcaSlicer {version}")
        sha256[arch] = digest.removeprefix("sha256:")
    ref = _get_json(f"{API}/git/ref/tags/{release['tag_name']}")["object"]
    if ref.get("type") == "tag":
        ref = _get_json(ref["url"])["object"]
    if ref.get("type") != "commit" or not re.fullmatch(r"[0-9a-f]{40}", ref.get("sha", "")):
        raise ValueError("OrcaSlicer release tag doesn't point at a commit")
    return {"version": version, "tag": release["tag_name"], "commit": ref["sha"], "sha256": sha256}


def bundle_version(commit):
    """The Anycubic profile bundle version at a commit (resources/profiles/Anycubic.json)."""
    version = _get_json(f"{RAW}/{commit}/resources/profiles/Anycubic.json", 1024 * 1024).get("version")
    if not isinstance(version, str) or not re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", version):
        raise ValueError("Invalid Anycubic profile bundle version")
    return version


def build_args(release):
    return "\n".join([
        f"ORCA_VERSION={release['version']}",
        f"ORCA_COMMIT={release['commit']}",
        f"ORCA_SHA256_AMD64={release['sha256']['amd64']}",
        f"ORCA_SHA256_ARM64={release['sha256']['arm64']}",
    ])


def check_updates(installed_version, installed_bundle, interval, publish):
    """Publishes (OrcaSlicer version, profile bundle version) when a newer release exists, else None."""
    checked = None
    while True:
        try:
            release = latest_release()
            if not newer(release["version"], installed_version):
                checked = None
                publish(None)
            elif checked != release["commit"]:
                publish((release["version"], bundle_version(release["commit"])))
                checked = release["commit"]
        except (OSError, ValueError, KeyError) as error:
            print(f"OrcaSlicer update check failed: {error}", flush=True)
        time.sleep(interval)


if __name__ == "__main__":
    import argparse

    parser = argparse.ArgumentParser(description="Print build arguments for the newest OrcaSlicer release, "
                                                 "or nothing when the published image is up to date.")
    parser.add_argument("--published", help="OrcaSlicer version bundled with the published image")
    args = parser.parse_args()
    latest = latest_release()
    if not args.published or newer(latest["version"], args.published):
        print(build_args(latest))
