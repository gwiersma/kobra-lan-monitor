"""Private HTTP adapter for the slicer CLI."""

import json
import os
import re
import shutil
import signal
import struct
import subprocess
import tempfile
import threading
import time
import zipfile
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

from flatten_slicer_profiles import flatten, flatten_for_cli, load_all
from profile_updates import check_updates

MAX_MODEL = 100 * 1024 * 1024
MAX_PROFILE = 256 * 1024
PROFILES = Path("/opt/kobra-slicer/profiles")
ENGINE = os.getenv("SLICER_ENGINE", "Anycubic Slicer Next")
CLI = os.getenv("SLICER_CLI", "/usr/bin/AnycubicSlicerNext")
VENDOR = Path(os.getenv("SLICER_VENDOR", "/usr/share/AnycubicSlicerNext/resources/profiles/Anycubic"))
MANIFEST = VENDOR.with_suffix(".json")
MAX_TRIANGLES = int(os.getenv("SLICER_MAX_TRIANGLES", "1000000"))
MAX_SLICE_TIME = int(os.getenv("SLICER_MAX_SLICE_TIME", "120"))
MAX_EXPANDED = 1024 * 1024 * 1024
MODEL_FILES = ("model.stl", "model.step", "model.stp", "model.3mf")
KINDS = ("machine", "process", "filament")
PLURAL = {"machine": "machines", "process": "processes", "filament": "filaments"}
SLICE_LOCK = threading.Lock()


class SliceError(Exception):
    pass


class State:
    def __init__(self):
        version, checksum = ("/opt/orca/VERSION", "/opt/orca/SHA256") if ENGINE == "OrcaSlicer" else (
            "/etc/anycubic-slicer-version", "/etc/anycubic-slicer-sha256")
        self.package_version = Path(version).read_text().strip()
        self.package_checksum = Path(checksum).read_text().strip()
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


def validate_project(path):
    with zipfile.ZipFile(path) as project:
        entries = project.infolist()
        names = {entry.filename.casefold() for entry in entries}
        if (len(entries) != len(names) or len(entries) > 10_000
                or sum(entry.file_size for entry in entries) > MAX_EXPANDED):
            raise SliceError("The 3MF archive contains duplicate entries or expands beyond the project limits.")
        for entry in entries:
            name = entry.filename
            if name.startswith("/") or ":" in name or "\\" in name or ".." in name.split("/"):
                raise SliceError("The 3MF archive contains an invalid entry path.")
            if name == "Metadata/project_settings.config" or re.fullmatch(
                    r"Metadata/(process|machine|filament)_settings[^/]*\.config", name):
                if entry.file_size > 4 * 1024 * 1024:
                    raise SliceError("The 3MF project settings are too large.")
                validate_scripts(json.loads(project.read(entry)))
        for required in ("Metadata/project_settings.config", "Metadata/model_settings.config"):
            if required not in project.namelist():
                raise SliceError("Choose a 3MF project with saved settings and plates.")


def validate_scripts(settings):
    scripts = settings.get("post_process", []) if isinstance(settings, dict) else None
    if isinstance(scripts, str):
        scripts = [scripts]
    if not isinstance(scripts, list) or any(not isinstance(script, str) or script.strip() for script in scripts):
        raise SliceError("Post-processing scripts are not supported.")


def unpack_request(path, work, defaults, state=None):
    with zipfile.ZipFile(path) as request:
        models = [entry for entry in request.infolist() if entry.filename in MODEL_FILES]
        if len(models) != 1 or not 0 < models[0].file_size <= MAX_MODEL:
            raise SliceError("Provide one STL, STEP or 3MF project between 1 byte and 100 MB.")
        model = models[0]
        path = work / model.filename
        with request.open(model) as source, path.open("wb") as target:
            header = source.read(84)
            if path.suffix == ".stl":
                binary = len(header) == 84 and model.file_size == 84 + 50 * struct.unpack_from("<I", header, 80)[0]
                if not binary and not header.lstrip().startswith(b"solid"):
                    raise SliceError("The uploaded file is not a valid STL model.")
            elif path.suffix != ".3mf" and not header.lstrip().startswith(b"ISO-10303-21;"):
                raise SliceError("The uploaded file is not a valid STEP model.")
            target.write(header)
            shutil.copyfileobj(source, target)

        plate = 0
        if path.suffix == ".3mf":
            validate_project(path)
            if "plate.json" in request.namelist():
                entry = request.getinfo("plate.json")
                if entry.file_size > 8:
                    raise SliceError("Invalid plate selection.")
                plate = json.loads(request.read(entry))
                if type(plate) is not int or not 1 <= plate <= 64:
                    raise SliceError("Invalid plate selection.")

        names = request.namelist()
        if "profile.json" not in names:
            if "selection.json" in names and state is not None:
                info = request.getinfo("selection.json")
                if info.file_size > 4096:
                    raise SliceError("The profile selection is too large.")
                return path, write_selection(json.loads(request.read(info)), work, state), plate
            return path, None if path.suffix == ".3mf" else PROFILES, plate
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
        validate_scripts(config[kind])
        (work / f"{kind}.json").write_text(json.dumps(config[kind]))
    return path, work, plate


def run_cli(command, work, timeout, log_name):
    with (work / log_name).open("wb") as log:
        process = subprocess.Popen(
            command, cwd=work, stdout=log, stderr=subprocess.STDOUT, start_new_session=True,
            env={**os.environ, "HOME": str(work), "TMPDIR": str(work)},
        )
        try:
            return process.wait(timeout=timeout)
        except subprocess.TimeoutExpired:
            os.killpg(process.pid, signal.SIGKILL)
            process.wait()
            raise


def slice_model(work, model, profiles, plate, timeout):
    output = work / "out"
    output.mkdir()
    deadline = time.monotonic() + timeout
    if model.suffix in (".step", ".stp"):
        mesh = work / "model.stl"
        result = run_cli(["gmsh", model.name, "-2", "-format", "stl", "-clmax", "1",
                          "-o", str(mesh), "-v", "2"], work, timeout, "step.log")
        if result or not mesh.is_file() or not 0 < mesh.stat().st_size <= MAX_MODEL:
            raise SliceError("Could not convert the STEP model to a printable mesh.")
        model = mesh

    project = model.suffix == ".3mf"
    command = [CLI, "--slice", str(plate), "--arrange", "0" if project else "1",
               "--mtcpp", str(MAX_TRIANGLES), "--mstpp", str(min(MAX_SLICE_TIME, timeout)),
               "--outputdir", str(output)]
    if ENGINE == "OrcaSlicer":
        data = work / "data"
        data.mkdir()
        (data / "system").symlink_to(VENDOR.parent, target_is_directory=True)
        command += ["--datadir", str(data)]
    if profiles is not None:
        command += ["--load-settings", f"{profiles / 'machine.json'};{profiles / 'process.json'}",
                    "--load-filaments", str(profiles / "filament.json")]
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise subprocess.TimeoutExpired(command, timeout)
    exit_code = run_cli([*command, model.name], work, remaining, "cli.log")

    archive = output / "model.gcode.3mf"
    result = output / "result.json"
    detail = {}
    if result.is_file():
        try:
            detail = json.loads(result.read_text())
        except ValueError:
            pass
    gcode = [file for file in output.glob("plate_*.gcode") if re.fullmatch(r"plate_[1-9][0-9]*\.gcode", file.name)
             and file.is_file() and (plate == 0 or file.name == f"plate_{plate}.gcode")]
    size = sum(file.stat().st_size for file in gcode)
    if exit_code or detail.get("return_code") != 0 or not gcode:
        reason = detail.get("error_string")
        if not reason or reason == "Success.":
            reason = "Check that the model is valid and fits the build plate."
        if project and ENGINE == "OrcaSlicer":
            reason += " For Anycubic Slicer Next projects, try the matching Anycubic backend."
        raise SliceError(f"{ENGINE} failed (exit {exit_code}). {reason[:300]}")
    if len(gcode) > 64 or size > MAX_EXPANDED:
        raise SliceError("The slicer output exceeds the plate or G-code size limit.")
    with zipfile.ZipFile(archive, "w") as result_archive:
        for file in gcode:
            result_archive.write(file, f"Metadata/{file.name}")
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
                "engine": ENGINE,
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
        timeout = min(timeout, MAX_SLICE_TIME)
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
                    model, profiles, plate = unpack_request(payload, work, self.server.state.defaults, self.server.state)
                except (zipfile.BadZipFile, KeyError, ValueError) as error:
                    raise SliceError("Invalid model or profile data.") from error
                archive = slice_model(work, model, profiles, plate, timeout)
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
    if MAX_TRIANGLES < 1 or not 1 <= MAX_SLICE_TIME <= 3600:
        raise ValueError("SLICER_MAX_TRIANGLES must be positive and SLICER_MAX_SLICE_TIME must be 1–3600 seconds.")
    state = State()
    interval = int(os.getenv("PROFILE_CHECK_INTERVAL_SECONDS", "86400"))
    if ENGINE == "Anycubic Slicer Next" and interval > 0:
        repo = os.getenv("ANYCUBIC_REPO", "https://cdn-platform-slicer.anycubicloud.com/prod").rstrip("/")
        threading.Thread(target=check_updates, args=(
            repo, state.package_version, state.package_checksum, state.profile_version, str(MANIFEST).lstrip("/"),
            interval, state.publish,
        ), daemon=True).start()
    with ThreadingHTTPServer(("0.0.0.0", 8080), Handler) as server:
        server.state = state
        server.serve_forever()
