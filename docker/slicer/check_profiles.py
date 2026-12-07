"""Build-time check of the Anycubic profiles against OrcaSlicer's CLI. Writes verified-machines.json.

1. Our flattening must slice the same as OrcaSlicer's own resolution of its system presets. For each
   sample, a small model is sliced twice: once with the system preset files themselves ("from":
   "system", so OrcaSlicer resolves the inherits chain from the vendor tree), and once with the
   complete profiles flatten_for_cli() writes. The G-code (the executable block) must be identical.
   Differences in the CONFIG block are listed: OrcaSlicer's own resolution adds defaults and metadata
   (plugins, printer_agent, ...) that don't change the G-code.
2. Every selectable printer profile is sliced once with a matching process and filament. The
   catalog only offers the printers that slice; the Kobra 3 / S1 / X family (the printers this app
   talks to) must all pass, or the build fails.
"""
import json
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

from flatten_slicer_profiles import flatten, flatten_for_cli, load_all

CLI = ["/opt/orca/libexec/orca-slicer-env", "/opt/orca/bin/orca-slicer"]
VENDOR = Path("/opt/orca-profiles/Anycubic")
KINDS = ("machine", "process", "filament")
SAMPLES = [
    ("Anycubic Kobra 3 Max 0.4 nozzle", "0.20mm Standard @Anycubic Kobra 3 Max 0.4 nozzle",
     "Anycubic PLA @Anycubic Kobra 3 Max 0.4 nozzle"),
    ("Anycubic Kobra S1 0.4 nozzle", "0.20mm Standard @Anycubic Kobra S1 0.4 nozzle",
     "Anycubic PETG @Anycubic Kobra S1 0.4 nozzle"),
]
# The printers this app can connect to over LAN: these must slice.
REQUIRED = ("Anycubic Kobra 3 ", "Anycubic Kobra 3 V2 ", "Anycubic Kobra 3 Max ", "Anycubic Kobra S1 ",
            "Anycubic Kobra S1 Max ", "Anycubic Kobra X ")


def write_model(path: Path) -> None:
    """A 20 mm tetrahedron as binary STL."""
    vertices = [(0, 0, 0), (20, 0, 0), (0, 20, 0), (0, 0, 20)]
    faces = [(0, 2, 1), (0, 1, 3), (0, 3, 2), (1, 2, 3)]
    with path.open("wb") as file:
        file.write(bytes(80) + struct.pack("<I", len(faces)))
        for face in faces:
            file.write(struct.pack("<12fH", 0, 0, 0, *[c for v in face for c in vertices[v]], 0))


def executable_block(gcode: Path) -> list[str]:
    lines, inside = [], False
    for line in gcode.read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith("; EXECUTABLE_BLOCK_START"):
            inside = True
        elif line.startswith("; EXECUTABLE_BLOCK_END"):
            break
        elif inside:
            lines.append(line)
    return lines


def config_block(gcode: Path) -> dict[str, str]:
    values, inside = {}, False
    for line in gcode.read_text(encoding="utf-8", errors="replace").splitlines():
        if line.startswith("; CONFIG_BLOCK_START"):
            inside = True
        elif line.startswith("; CONFIG_BLOCK_END"):
            break
        elif inside and " = " in line:
            key, value = line[2:].split(" = ", 1)
            values[key] = value
    return values


def slice_with(work: Path, files: dict[str, str]) -> tuple[Path | None, str]:
    """Slices the model with machine/process/filament files. Returns (G-code file, error)."""
    (work / "out").mkdir(parents=True)
    (work / "data").mkdir()
    write_model(work / "model.stl")
    result = subprocess.run(
        [*CLI, "--datadir", "data", "--slice", "0", "--arrange", "1",
         "--load-settings", f"{files['machine']};{files['process']}", "--load-filaments", files["filament"],
         "--outputdir", "out", "model.stl"],
        cwd=work, env={"HOME": str(work), "TMPDIR": str(work), "PATH": "/usr/bin:/bin"},
        capture_output=True, text=True, timeout=300, check=False)
    gcode = work / "out" / "plate_1.gcode"
    if result.returncode or not gcode.is_file():
        try:
            reason = json.loads((work / "out" / "result.json").read_text()).get("error_string", "")
        except (OSError, ValueError):
            reason = ""
        detail = [line for line in (result.stdout + result.stderr).splitlines() if "not in range" in line]
        return None, f"exit {result.returncode}: {reason} {' '.join(detail)}".strip()
    return gcode, ""


def flat_files(work: Path, names, bundle) -> dict[str, str]:
    work.mkdir(parents=True)
    files = {}
    for kind, name in zip(KINDS, names):
        (work / f"{kind}.json").write_text(json.dumps(flatten_for_cli(kind, name, bundle)))
        files[kind] = str(work / f"{kind}.json")
    return files


def system_file(kind: str, name: str) -> str:
    matches = [path for path in (VENDOR / kind).rglob("*.json")
               if json.loads(path.read_text(encoding="utf-8")).get("name") == name]
    if len(matches) != 1:
        sys.exit(f"system preset {name!r} not found exactly once")
    return str(matches[0])


def compare(bundle, temp: Path) -> bool:
    failed = False
    for index, names in enumerate(SAMPLES):
        own, error = slice_with(temp / f"own{index}", {k: system_file(k, n) for k, n in zip(KINDS, names)})
        if own is None:
            sys.exit(f"OrcaSlicer can't slice its own preset {names}: {error}")
        ours, error = slice_with(temp / f"flat{index}", flat_files(temp / f"flatfiles{index}", names, bundle))
        if ours is None:
            sys.exit(f"Our flattened profiles don't slice {names}: {error}")
        own_code, our_code = executable_block(own), executable_block(ours)
        same = own_code == our_code and len(own_code) > 1000
        own_config, our_config = config_block(own), config_block(ours)
        differing = sorted(key for key in own_config.keys() | our_config.keys() if own_config.get(key) != our_config.get(key))
        print(f"{names[1]} / {names[2]}: {len(own_code)} G-code lines, {'identical' if same else 'DIFFERENT'}; "
              f"config differs in {', '.join(differing) or 'nothing'}")
        failed |= not same
    return not failed


def selectable(bundle, kind):
    return [name for name, data in bundle.items() if data.get("type") == kind and data.get("instantiation") == "true"]


def verify_machines(bundle, temp: Path) -> list[str]:
    processes, filaments = selectable(bundle, "process"), selectable(bundle, "filament")
    compatible = {name: set(flatten(name, bundle).get("compatible_printers") or []) for name in processes + filaments}
    verified, failures = [], {}
    for index, machine in enumerate(sorted(selectable(bundle, "machine"))):
        procs = [name for name in processes if machine in compatible[name]]
        fils = [name for name in filaments if machine in compatible[name]]
        if not procs or not fils:
            failures[machine] = "no compatible process or filament profile"
            continue
        process = next((name for name in sorted(procs) if "Standard" in name), sorted(procs)[0])
        filament = next((name for name in sorted(fils) if name.startswith("Anycubic PLA @")), sorted(fils)[0])
        names = (machine, process, filament)
        config, error = slice_with(temp / f"m{index}", flat_files(temp / f"mfiles{index}", names, bundle))
        if config is None:
            failures[machine] = error
        else:
            verified.append(machine)
    for machine, error in sorted(failures.items()):
        print(f"not offered: {machine}: {error}")
    required = [machine for machine in failures if machine.startswith(REQUIRED)]
    if required:
        sys.exit(f"Printers this app supports don't slice: {', '.join(required)}")
    print(f"{len(verified)} printer profiles slice")
    return verified


def main() -> None:
    out = Path(sys.argv[1])
    bundle = load_all(VENDOR)
    with tempfile.TemporaryDirectory() as temp:
        if not compare(bundle, Path(temp)):
            sys.exit("Flattened profiles don't match OrcaSlicer's own preset resolution.")
        out.write_text(json.dumps(verify_machines(bundle, Path(temp))))


if __name__ == "__main__":
    main()
