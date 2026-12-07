"""Private HTTP adapter for Anycubic Slicer Next."""

import json
import os
import shutil
import signal
import struct
import subprocess
import tempfile
import threading
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from flatten_slicer_profiles import flatten, flatten_for_cli, load_all
from profile_updates import check_updates

MAX_MODEL = 100 * 1024 * 1024
MAX_PROFILE = 256 * 1024
PROFILES = Path("/opt/kobra-slicer/profiles")
VENDOR = Path("/usr/share/AnycubicSlicerNext/resources/profiles/Anycubic")
MANIFEST = Path("/usr/share/AnycubicSlicerNext/resources/profiles/Anycubic.json")
KINDS = ("machine", "process", "filament")
PLURAL = {"machine": "machines", "process": "processes", "filament": "filaments"}
SLICE_LOCK = threading.Lock()


class SliceError(Exception):
    pass


class State:
    def __init__(self):
        self.package_version = Path("/etc/anycubic-slicer-version").read_text().strip()
        self.package_checksum = Path("/etc/anycubic-slicer-sha256").read_text().strip()
        self.profile_version = json.loads(MANIFEST.read_text())["version"]
        self.defaults = {kind: json.loads((PROFILES / f"{kind}.json").read_text()) for kind in KINDS}
        self.all = load_all(VENDOR)
        self.catalog = build_catalog(self.all, self.profile_version)
        self.update = None

    def publish(self, update):
        self.update = update


def _first(value):
    return value[0] if isinstance(value, list) and value else value


def build_catalog(profiles, version):
    """The selectable (instantiation "true") Anycubic profiles, with what the UI needs to filter."""
    machines, processes, filaments = [], [], []
    for name, data in profiles.items():
        if data.get("instantiation") != "true":
            continue
        flat = flatten(name, profiles)
        kind = data.get("type")
        if kind == "machine":
            machines.append({"name": name, "model": flat.get("printer_model"),
                             "nozzle": _first(flat.get("nozzle_diameter"))})
        elif kind == "process":
            processes.append({"name": name, "layerHeight": flat.get("layer_height"),
                              "compatible": flat.get("compatible_printers") or []})
        elif kind == "filament":
            filaments.append({"name": name, "type": _first(flat.get("filament_type")),
                              "vendor": _first(flat.get("filament_vendor")),
                              "compatible": flat.get("compatible_printers") or []})
    key = lambda item: item["name"].lower()
    return {"version": version, "machines": sorted(machines, key=key),
            "processes": sorted(processes, key=key), "filaments": sorted(filaments, key=key)}


def write_selection(selection, work, state):
    """Flattens a chosen machine/process/filament set (names from the catalog) into work/."""
    if not isinstance(selection, dict) or set(selection) != set(KINDS):
        raise SliceError("A profile selection must name a machine, process and filament profile.")
    entries = {}
    for kind in KINDS:
        name = selection[kind]
        entries[kind] = next((item for item in state.catalog[PLURAL[kind]]
                              if isinstance(name, str) and item["name"] == name), None)
        if entries[kind] is None:
            raise SliceError(f"Unknown {kind} profile: {str(name)[:120]}")
    machine = selection["machine"]
    for kind in ("process", "filament"):
        if machine not in entries[kind]["compatible"]:
            raise SliceError(f"The {kind} profile is not compatible with {machine}.")
    for kind in KINDS:
        (work / f"{kind}.json").write_text(json.dumps(flatten_for_cli(kind, selection[kind], state.all)))
    return work


def unpack_request(path, work, defaults, state=None):
    with zipfile.ZipFile(path) as request:
        model = request.getinfo("model.stl")
        if not 0 < model.file_size <= MAX_MODEL:
            raise SliceError("STL models must be between 1 byte and 100 MB.")
        with request.open(model) as source, (work / "model.stl").open("wb") as target:
            header = source.read(84)
            binary = len(header) == 84 and model.file_size == 84 + 50 * struct.unpack_from("<I", header, 80)[0]
            if not binary and not header.lstrip().startswith(b"solid"):
                raise SliceError("The uploaded file is not a valid STL model.")
            target.write(header)
            shutil.copyfileobj(source, target)

        names = request.namelist()
        if "profile.json" not in names:
            if "selection.json" in names and state is not None:
                info = request.getinfo("selection.json")
                if info.file_size > 4096:
                    raise SliceError("The profile selection is too large.")
                return write_selection(json.loads(request.read(info)), work, state)
            return PROFILES
        profile = request.getinfo("profile.json")
        if profile.file_size > MAX_PROFILE:
            raise SliceError("The custom profile exceeds 256 KB.")
        config = json.loads(request.read(profile))

    if not isinstance(config, dict) or set(config) != set(KINDS):
        raise SliceError("A custom profile must contain machine, process and filament settings.")
    for kind in KINDS:
        if not isinstance(config[kind], dict) or any(
            config[kind].get(key) != defaults[kind].get(key) for key in ("name", "inherits", "from")
        ):
            raise SliceError(f"The custom {kind} profile has an incompatible base.")
        (work / f"{kind}.json").write_text(json.dumps(config[kind]))
    return work


def slice_model(work, profiles, timeout):
    output = work / "out"
    output.mkdir()
    with (work / "cli.log").open("wb") as log:
        process = subprocess.Popen(
            ["/usr/bin/AnycubicSlicerNext", "--slice", "0", "--arrange", "1",
             "--load-settings", f"{profiles / 'machine.json'};{profiles / 'process.json'}",
             "--load-filaments", str(profiles / "filament.json"), "--outputdir", str(output),
             "--export-3mf", "model.gcode.3mf", "model.stl"],
            cwd=work, stdout=log, stderr=subprocess.STDOUT, start_new_session=True,
            env={**os.environ, "HOME": str(work), "TMPDIR": str(work)},
        )
        try:
            process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
            process.wait()
            raise

    archive = output / "model.gcode.3mf"
    result = output / "result.json"
    detail = {}
    if result.is_file():
        try:
            detail = json.loads(result.read_text())
        except ValueError:
            pass
    if process.returncode or detail.get("return_code") != 0 or not archive.is_file():
        reason = detail.get("error_string")
        if not reason or reason == "Success.":
            reason = "Check that the STL is valid and fits the build plate."
        raise SliceError(f"Anycubic Slicer Next failed (exit {process.returncode}). {reason[:300]}")
    return archive


class Handler(BaseHTTPRequestHandler):
    def setup(self):
        super().setup()
        self.connection.settimeout(15)

    def send_json(self, status, data):
        body = json.dumps(data).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def log_request(self, code="-", size="-"):
        if self.path != "/healthz" or code != 200:
            super().log_request(code, size)

    def do_GET(self):
        state = self.server.state
        if self.path == "/healthz":
            package, bundle = state.update or (None, None)
            self.send_json(200, {
                "packageVersion": state.package_version,
                "profileVersion": state.profile_version,
                "availablePackageVersion": package,
                "availableProfileVersion": bundle,
            })
        elif self.path == "/profiles":
            self.send_json(200, state.defaults)
        elif self.path == "/catalog":
            self.send_json(200, state.catalog)
        else:
            self.send_error(404)

    def do_POST(self):
        if self.path != "/slice":
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            timeout = int(self.headers.get("X-Slice-Timeout", "120"))
            if not 0 < length <= MAX_MODEL + MAX_PROFILE + 4096 or not 1 <= timeout <= 3600:
                raise ValueError()
        except ValueError:
            self.send_json(400, {"error": "Invalid slice request size or timeout."})
            return
        if not SLICE_LOCK.acquire(blocking=False):
            self.send_json(409, {"error": "The slicer is busy. Try again shortly."})
            return
        try:
            with tempfile.TemporaryDirectory(prefix="slice-") as temp:
                work = Path(temp)
                payload = work / "input.zip"
                with payload.open("wb") as file:
                    while length:
                        chunk = self.rfile.read(min(length, 1024 * 1024))
                        if not chunk:
                            raise SliceError("The model upload ended early.")
                        file.write(chunk)
                        length -= len(chunk)
                try:
                    profiles = unpack_request(payload, work, self.server.state.defaults, self.server.state)
                except (zipfile.BadZipFile, KeyError, ValueError) as error:
                    raise SliceError("Invalid model or profile data.") from error
                archive = slice_model(work, profiles, timeout)
                self.send_response(200)
                self.send_header("Content-Type", "application/zip")
                self.send_header("Content-Length", str(archive.stat().st_size))
                self.end_headers()
                with archive.open("rb") as file:
                    shutil.copyfileobj(file, self.wfile)
        except SliceError as error:
            self.send_json(422, {"error": str(error)})
        except subprocess.TimeoutExpired:
            self.send_json(504, {"error": f"Slicing timed out after {timeout} seconds."})
        except (TimeoutError, ConnectionError):
            pass
        except OSError as error:
            self.log_error("Slice workspace error: %s", error)
            self.send_json(500, {"error": "The slicer could not read or write its workspace."})
        finally:
            SLICE_LOCK.release()


if __name__ == "__main__":
    state = State()
    interval = int(os.getenv("PROFILE_CHECK_INTERVAL_SECONDS", "86400"))
    if interval > 0:
        repo = os.getenv("ANYCUBIC_REPO", "https://cdn-platform-slicer.anycubicloud.com/prod").rstrip("/")
        threading.Thread(target=check_updates, args=(
            repo, state.package_version, state.package_checksum, state.profile_version, str(MANIFEST).lstrip("/"),
            interval, state.publish,
        ), daemon=True).start()
    with ThreadingHTTPServer(("0.0.0.0", 8080), Handler) as server:
        server.state = state
        server.serve_forever()
