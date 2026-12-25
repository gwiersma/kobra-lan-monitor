"""Private HTTP adapter for headless OrcaSlicer, with OrcaSlicer's Anycubic profiles."""

import hmac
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
from urllib.parse import parse_qs, urlsplit

from flatten_slicer_profiles import SETTINGS_ID, fix_for_cli, flatten, flatten_for_cli, load_all
from orca_updates import check_updates

MAX_MODEL = 100 * 1024 * 1024
MAX_PROFILE = 256 * 1024
PROFILES = Path("/opt/kobra-slicer/profiles")
# orca-slicer-env sets up the library path of the unpacked AppImage, like its AppRun does.
CLI = ["/opt/orca/libexec/orca-slicer-env", "/opt/orca/bin/orca-slicer"]
VENDOR = Path("/opt/orca-profiles/Anycubic")
# The printer profiles that sliced at build time (check_profiles.py); only these are offered.
VERIFIED = Path("/opt/kobra-slicer/verified-machines.json")
# 127.0.0.1 when the app shares the network namespace (Kubernetes sidecar); 0.0.0.0 for a separate container.
BIND = os.getenv("SLICER_BIND", "0.0.0.0")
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
        self.package_version = Path("/etc/orca-slicer-version").read_text().strip()
        self.profile_version = json.loads(MANIFEST.read_text())["version"]
        self.defaults = {kind: json.loads((PROFILES / f"{kind}.json").read_text()) for kind in KINDS}
        self.all = load_all(VENDOR)
        self.catalog = build_catalog(self.all, self.profile_version, set(json.loads(VERIFIED.read_text())))
        self.update = None

    def publish(self, update):
        self.update = update


def _first(value):
    return value[0] if isinstance(value, list) and value else value


def build_catalog(profiles, version, verified=None):
    """The selectable (instantiation "true") Anycubic profiles, with what the UI needs to filter.

    verified: the printer profiles that sliced at build time; other printers are left out.
    """
    machines, processes, filaments = [], [], []
    for name, data in profiles.items():
        if data.get("instantiation") != "true":
            continue
        if data.get("type") == "machine" and verified is not None and name not in verified:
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


# Keys of an exported user preset that describe the preset rather than set slice settings.
IMPORT_METADATA = {"name", "inherits", "from", "version", "type", "instantiation", "setting_id", "filament_id",
                   "print_settings_id", "filament_settings_id", "printer_settings_id", "is_custom_defined",
                   "base_id", "updated_time", "user_id", "compatible_printers", "compatible_printers_condition",
                   "compatible_prints", "compatible_prints_condition"}


# Printer settings that aren't about slicing: where to send the G-code, files on someone's computer, and what the
# base profile decides. The app removes the address and key before it stores a profile (SliceImports.WithoutHost).
MACHINE_IGNORED = {"printer_agent", "bed_custom_texture", "bed_custom_model", "printer_model", "printer_variant"}


def _is_host_setting(key):
    return key.startswith(("print_host", "printhost_")) or key in MACHINE_IGNORED


def resolve_import(raw, state):
    """Checks an exported OrcaSlicer printer, process or filament preset (#27) against the system profiles.

    Returns the catalog entry plus the settings it changes. A preset must be based on (inherit from) a
    selectable Anycubic profile of this bundle.
    """
    if not isinstance(raw, dict):
        raise SliceError("A profile must be a JSON object.")
    name = raw.get("name")
    if not isinstance(name, str) or not name.strip() or len(name) > 120 or any(ord(c) < 32 for c in name):
        raise SliceError("The profile has no valid name.")
    name = name.strip()
    base = raw.get("inherits")
    if not isinstance(base, str) or not base:
        raise SliceError(f"{name}: only profiles based on an Anycubic profile in OrcaSlicer can be imported "
                         "(its inherits setting is empty).")
    kind = next((kind for kind in KINDS
                 if any(item["name"] == base for item in state.catalog[PLURAL[kind]])), None)
    if kind is None:
        raise SliceError(f"{name}: it is based on \"{base[:120]}\", which is not a selectable profile "
                         f"in Anycubic profile bundle {state.catalog['version']}.")
    if any(item["name"] == name for items in PLURAL.values() for item in state.catalog[items]):
        raise SliceError(f"{name}: a built-in profile already has this name. Rename it in OrcaSlicer first.")
    try:
        validate_scripts(raw)
    except SliceError as error:
        raise SliceError(f"{name}: {error}") from None

    flat = flatten(base, state.all)
    # A setting the base leaves at its default is still a setting when another profile of this kind has it.
    known = {key: value for data in state.all.values() if data.get("type") == kind for key, value in data.items()} | flat
    settings, ignored = {}, []
    for key, value in raw.items():
        if key in IMPORT_METADATA or kind == "machine" and _is_host_setting(key):
            continue
        if key not in known:
            ignored.append(key)
            continue
        expected = known[key]
        valid = (isinstance(value, str) if isinstance(expected, str)
                 else isinstance(value, list) and all(isinstance(item, str) for item in value))
        if not valid:
            raise SliceError(f"{name}: {key} must be {'text' if isinstance(expected, str) else 'a list of text'}.")
        settings[key] = value

    entry = next(item for item in state.catalog[PLURAL[kind]] if item["name"] == base)
    if kind == "machine":
        nozzle = settings.get("nozzle_diameter", flat.get("nozzle_diameter"))
        return {"kind": kind, "name": name, "base": base, "compatible": [], "settings": settings, "ignored": sorted(ignored),
                "model": entry["model"], "nozzle": _first(nozzle)}
    compatible = raw.get("compatible_printers")
    if compatible in (None, "", []):
        compatible = entry["compatible"]
    machines = {item["name"] for item in state.catalog["machines"]}
    if not isinstance(compatible, list) or not all(isinstance(item, str) for item in compatible):
        raise SliceError(f"{name}: compatible_printers must be a list of printer profiles.")
    compatible = [item for item in compatible if item in machines]
    if not compatible:
        raise SliceError(f"{name}: it doesn't suit any Anycubic printer profile in this bundle.")

    merged = {**flat, **settings}
    result = {"kind": kind, "name": name, "base": base, "compatible": compatible, "settings": settings,
              "ignored": sorted(ignored)}
    if kind == "process":
        result["layerHeight"] = merged.get("layer_height")
    else:
        result["type"] = _first(merged.get("filament_type"))
        result["vendor"] = _first(merged.get("filament_vendor"))
    return result


def import_for_cli(resolved, state):
    """The complete CLI profile of a checked import: its base profile with the import's settings on top."""
    kind = resolved["kind"]
    profile = flatten_for_cli(kind, resolved["base"], state.all)
    profile.update(resolved["settings"])
    profile["name"] = resolved["name"]
    profile[SETTINGS_ID[kind]] = resolved["name"]
    if kind == "machine":
        return fix_for_cli(kind, profile)
    profile["compatible_printers"] = resolved["compatible"]
    return profile


def write_selection(selection, work, state):
    """Flattens a chosen machine/process/filament set (names from the catalog) into work/.

    "imports" may carry the exported presets for the profiles that were imported (#27).
    """
    if not isinstance(selection, dict) or not set(KINDS) <= set(selection) <= {*KINDS, "imports"}:
        raise SliceError("A profile selection must name a machine, process and filament profile.")
    imports = selection.get("imports") or {}
    if not isinstance(imports, dict) or set(imports) - set(KINDS):
        raise SliceError("Invalid imported profiles.")
    entries, profiles = {}, {}
    for kind in KINDS:
        name = selection[kind]
        if kind in imports:
            resolved = resolve_import(imports[kind], state)
            if resolved["kind"] != kind or resolved["name"] != name:
                raise SliceError(f"The imported {kind} profile doesn't match the selection.")
            entries[kind], profiles[kind] = resolved, import_for_cli(resolved, state)
            continue
        entries[kind] = next((item for item in state.catalog[PLURAL[kind]]
                              if isinstance(name, str) and item["name"] == name), None)
        if entries[kind] is None:
            raise SliceError(f"Unknown {kind} profile: {str(name)[:120]}")
        profiles[kind] = flatten_for_cli(kind, name, state.all)
    machine = selection["machine"]
    # What suits a printer profile also suits the imported ones based on it.
    base = entries["machine"].get("base", machine)
    for kind in ("process", "filament"):
        if base not in entries[kind]["compatible"]:
            raise SliceError(f"The {kind} profile is not compatible with {machine}.")
        if base != machine:
            profiles[kind]["compatible_printers"] = [*entries[kind]["compatible"], machine]
    for kind in KINDS:
        (work / f"{kind}.json").write_text(json.dumps(profiles[kind]))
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
                if info.file_size > 3 * MAX_PROFILE + 4096:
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


# Slice options that may be changed on top of the chosen profile (#24): process key -> (kind, limits).
# Every value was checked to slice with OrcaSlicer 2.5.3.
INFILL_PATTERNS = ("rectilinear", "alignedrectilinear", "grid", "line", "cubic", "triangles", "tri-hexagon",
                   "gyroid", "honeycomb", "3dhoneycomb", "adaptivecubic", "lightning", "concentric",
                   "crosshatch", "supportcubic", "hilbertcurve", "archimedeanchords", "octagramspiral")
OPTIONS = {
    "layer_height": ("float", 0.04, 1.2),
    "wall_loops": ("int", 0, 20),
    "top_shell_layers": ("int", 0, 100),
    "bottom_shell_layers": ("int", 0, 100),
    "sparse_infill_density": ("percent", 0, 100),
    "sparse_infill_pattern": ("enum", INFILL_PATTERNS),
    "enable_support": ("bool",),
    "support_type": ("enum", ("normal(auto)", "tree(auto)")),
    "support_on_build_plate_only": ("bool",),
    "brim_type": ("enum", ("auto_brim", "no_brim", "outer_only", "inner_only", "outer_and_inner", "brim_ears")),
    "brim_width": ("float", 0, 50),
}


def parse_options(raw):
    """Validates options.json: {"settings": {key: value}, "arrange": bool, "orient": bool}."""
    if not isinstance(raw, dict) or set(raw) - {"settings", "arrange", "orient"}:
        raise SliceError("Invalid slice options.")
    settings = raw.get("settings") or {}
    arrange, orient = raw.get("arrange", True), raw.get("orient", False)
    if not isinstance(settings, dict) or type(arrange) is not bool or type(orient) is not bool:
        raise SliceError("Invalid slice options.")
    values = {}
    for key, value in settings.items():
        spec = OPTIONS.get(key)
        if spec is None:
            raise SliceError(f"Unknown slice option: {str(key)[:60]}")
        kind = spec[0]
        if kind == "bool" and type(value) is bool:
            values[key] = "1" if value else "0"
        elif kind == "enum" and value in spec[1]:
            values[key] = value
        elif kind in ("int", "percent") and type(value) is int and spec[1] <= value <= spec[2]:
            values[key] = f"{value}%" if kind == "percent" else str(value)
        elif kind == "float" and type(value) in (int, float) and spec[1] <= value <= spec[2]:
            values[key] = f"{value:.3f}".rstrip("0").rstrip(".")
        else:
            raise SliceError(f"Invalid value for {key}.")
    return values, arrange, orient


def apply_options(profiles, work, values):
    """Writes the profiles with the option values into work/ (the defaults directory is read-only)."""
    if profiles != work:
        for kind in KINDS:
            shutil.copyfile(profiles / f"{kind}.json", work / f"{kind}.json")
    process = json.loads((work / "process.json").read_text())
    process.update(values)
    (work / "process.json").write_text(json.dumps(process))
    return work


def option_values(state, process):
    """The option values of a process profile from the catalog, or of the default profile."""
    if process is None:
        settings = state.defaults["process"]
    elif process in {item["name"] for item in state.catalog["processes"]}:
        settings = flatten(process, state.all)
    else:
        raise SliceError("Unknown process profile.")
    return {key: settings.get(key) for key in OPTIONS}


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


def slice_model(work, model, profiles, plate, timeout, arrange=True, orient=False):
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
    (work / "data").mkdir(exist_ok=True)
    command = [*CLI, "--datadir", str(work / "data"), "--slice", str(plate), "--arrange", "1" if arrange and not project else "0",
               "--orient", "1" if orient and not project else "0",
               "--mtcpp", str(MAX_TRIANGLES), "--mstpp", str(min(MAX_SLICE_TIME, timeout)),
               "--outputdir", str(output)]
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
        raise SliceError(f"OrcaSlicer failed (exit {exit_code}). {reason[:300]}")
    if len(gcode) > 64 or size > MAX_EXPANDED:
        raise SliceError("The slicer output exceeds the plate or G-code size limit.")
    with zipfile.ZipFile(archive, "w") as result_archive:
        for file in gcode:
            result_archive.write(file, f"Metadata/{file.name}")
    return archive


def expected_token():
    """The shared token (#55): SLICER_TOKEN, or the file SLICER_TOKEN_FILE that the app writes.

    None means no token is configured and every request is allowed (the old behaviour). A token file
    that's configured but missing or empty refuses everything until the app has written it.
    """
    token = os.getenv("SLICER_TOKEN", "").strip()
    if token:
        return token
    path = os.getenv("SLICER_TOKEN_FILE", "").strip()
    if not path:
        return None
    try:
        return Path(path).read_text().strip() or ""
    except OSError:
        return ""


def authorized(header, expected):
    if expected is None:
        return True
    prefix = "Bearer "
    supplied = header[len(prefix):].strip() if header and header.startswith(prefix) else ""
    return bool(expected) and hmac.compare_digest(supplied.encode(), expected.encode())


class Handler(BaseHTTPRequestHandler):
    def setup(self):
        super().setup()
        self.connection.settimeout(15)

    def refuse_unauthorized(self):
        """Every endpoint but /healthz (probes) needs the shared token when one is configured."""
        if self.path == "/healthz" or authorized(self.headers.get("Authorization"), expected_token()):
            return False
        self.send_json(401, {"error": "Missing or wrong slicer token."})
        return True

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

    def check_import(self):
        """Checks one exported preset without slicing: POST /imports/check with the preset JSON."""
        try:
            length = int(self.headers.get("Content-Length", "0"))
            if not 0 < length <= MAX_PROFILE:
                raise ValueError()
            raw = json.loads(self.rfile.read(length))
        except ValueError:
            self.send_json(400, {"error": "The profile must be a JSON file of up to 256 KB."})
            return
        try:
            self.send_json(200, resolve_import(raw, self.server.state))
        except SliceError as error:
            self.send_json(422, {"error": str(error)})

    def do_GET(self):
        if self.refuse_unauthorized():
            return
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
        elif urlsplit(self.path).path == "/options":
            process = parse_qs(urlsplit(self.path).query).get("process", [None])[0]
            try:
                self.send_json(200, option_values(state, process))
            except SliceError as error:
                self.send_json(404, {"error": str(error)})
        else:
            self.send_error(404)

    def do_POST(self):
        if self.refuse_unauthorized():
            return
        if self.path == "/imports/check":
            self.check_import()
            return
        if self.path != "/slice":
            self.send_error(404)
            return
        try:
            length = int(self.headers.get("Content-Length", "0"))
            timeout = int(self.headers.get("X-Slice-Timeout", "120"))
            if not 0 < length <= MAX_MODEL + 4 * MAX_PROFILE + 16384 or not 1 <= timeout <= 3600:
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
                    with zipfile.ZipFile(payload) as request:
                        raw = None
                        if "options.json" in request.namelist():
                            if request.getinfo("options.json").file_size > 4096:
                                raise SliceError("The slice options are too large.")
                            raw = json.loads(request.read("options.json"))
                except (zipfile.BadZipFile, KeyError, ValueError) as error:
                    raise SliceError("Invalid model or profile data.") from error
                arrange, orient = True, False
                if raw is not None:
                    values, arrange, orient = parse_options(raw)
                    if model.suffix == ".3mf" and (values or orient):
                        raise SliceError("Slice options don't apply to 3MF projects: they use their own settings.")
                    if values:
                        profiles = apply_options(profiles, work, values)
                archive = slice_model(work, model, profiles, plate, timeout, arrange, orient)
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
    if interval > 0:
        threading.Thread(target=check_updates, args=(
            state.package_version, state.profile_version, interval, state.publish,
        ), daemon=True).start()
    with ThreadingHTTPServer((BIND, 8080), Handler) as server:
        server.state = state
        server.serve_forever()
