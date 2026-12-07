"""Build-time check: our flattened profiles must give the same slice settings as Slicer Next's own
resolution of its system presets.

For each sample combination this slices a small model twice:
1. with near-empty user presets that only name their system preset, so Slicer Next itself resolves
   the inherits chain from its bundle;
2. with the complete profiles flatten_for_cli() writes (what the sidecar sends for a selection).

The CONFIG block in both G-code files must match. The one known exception is filament_ids:
Slicer Next leaves it empty for a user preset, our flattened copy keeps the system preset's ID.
"""
import json
import struct
import subprocess
import sys
import tempfile
from pathlib import Path

from flatten_slicer_profiles import SETTINGS_ID, flatten_for_cli, load_all

CLI = "/usr/bin/AnycubicSlicerNext"
VENDOR = Path("/usr/share/AnycubicSlicerNext/resources/profiles/Anycubic")
KINDS = ("machine", "process", "filament")
SAMPLES = [
    ("Anycubic Kobra 3 Max 0.4 nozzle", "0.20mm Standard @Anycubic Kobra 3 Max 0.4 nozzle",
     "Anycubic PLA @Anycubic Kobra 3 Max 0.4 nozzle"),
    ("Anycubic Kobra 3 Max 0.6 nozzle", "0.30mm Standard @Anycubic Kobra 3 Max 0.6 nozzle",
     "Anycubic PETG @Anycubic Kobra 3 Max 0.6 nozzle"),
    ("Anycubic Kobra 3 0.4 nozzle", "0.16mm High Quality @Anycubic Kobra 3 0.4 nozzle",
     "Anycubic ABS @Anycubic Kobra 3 0.4 nozzle"),
]
ALLOWED = {"filament_ids"}


def write_model(path: Path) -> None:
    """A 20 mm tetrahedron as binary STL."""
    vertices = [(0, 0, 0), (20, 0, 0), (0, 20, 0), (0, 0, 20)]
    faces = [(0, 2, 1), (0, 1, 3), (0, 3, 2), (1, 2, 3)]
    with path.open("wb") as file:
        file.write(bytes(80) + struct.pack("<I", len(faces)))
        for face in faces:
            file.write(struct.pack("<12fH", 0, 0, 0, *[c for v in face for c in vertices[v]], 0))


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


def slice_with(work: Path, profiles: dict[str, dict]) -> dict[str, str]:
    work.mkdir()
    for kind, profile in profiles.items():
        (work / f"{kind}.json").write_text(json.dumps(profile))
    write_model(work / "model.stl")
    result = subprocess.run(
        [CLI, "--slice", "0", "--arrange", "1", "--load-settings", "machine.json;process.json",
         "--load-filaments", "filament.json", "--outputdir", "out", "model.stl"],
        cwd=work, env={"HOME": str(work), "TMPDIR": str(work), "PATH": "/usr/bin:/bin"},
        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=300, check=False)
    gcode = work / "out" / "plate_1.gcode"
    if result.returncode or not gcode.is_file():
        sys.exit(f"slicing failed (exit {result.returncode}) in {work.name}")
    return config_block(gcode)


def main() -> None:
    bundle = load_all(VENDOR)
    failed = False
    with tempfile.TemporaryDirectory() as temp:
        for index, names in enumerate(SAMPLES):
            stubs = {kind: {"type": kind, "name": name, "inherits": name, "from": "user", SETTINGS_ID[kind]: name}
                     for kind, name in zip(KINDS, names)}
            flat = {kind: flatten_for_cli(kind, name, bundle) for kind, name in zip(KINDS, names)}
            own = slice_with(Path(temp) / f"own{index}", stubs)
            ours = slice_with(Path(temp) / f"flat{index}", flat)
            differing = sorted(key for key in own.keys() | ours.keys()
                               if own.get(key) != ours.get(key) and key not in ALLOWED)
            print(f"{names[1]} / {names[2]}: {len(own)} settings, {len(differing)} differ")
            for key in differing:
                print(f"  {key}: Slicer Next {own.get(key)!r}, flattened {ours.get(key)!r}")
            failed |= bool(differing) or len(own) < 400
    if failed:
        sys.exit("Flattened profiles don't match Slicer Next's own preset resolution.")


if __name__ == "__main__":
    main()
