#!/usr/bin/env python3
"""Flatten Anycubic Slicer Next / OrcaSlicer system profiles for the command-line slicer.

The CLI only accepts complete profiles: every "inherits" chain is merged parent-first into one
JSON per profile. "inherits" then has to point at the profile's own system name, otherwise the CLI
refuses with "process not compatible with printer" (it compares the process' compatible_printers
with the machine's inherits, see src/OrcaSlicer.cpp).

Usage: flatten_slicer_profiles.py <profiles/Anycubic dir> <out dir> <machine name> <process name> <filament name>
Writes machine.json, process.json and filament.json to <out dir>.
"""
import json
import pathlib
import sys


def load_all(vendor_dir: pathlib.Path) -> dict[str, dict]:
    profiles = {}
    for kind in ("machine", "process", "filament"):
        for path in (vendor_dir / kind).rglob("*.json"):
            data = json.loads(path.read_text(encoding="utf-8"))
            if "name" in data:
                profiles[data["name"]] = data
    return profiles


def flatten(name: str, profiles: dict[str, dict], seen=()) -> dict:
    if name not in profiles:
        raise KeyError(f"profile not found: {name!r}")
    if name in seen:
        raise ValueError(f"inherits loop at {name!r}")
    own = profiles[name]
    parent = own.get("inherits")
    merged = flatten(parent, profiles, seen + (name,)) if parent else {}
    merged.update(own)
    return merged


SETTINGS_ID = {"machine": "printer_settings_id", "process": "print_settings_id", "filament": "filament_settings_id"}


def flatten_for_cli(kind: str, name: str, profiles: dict[str, dict]) -> dict:
    """One complete profile in the shape the CLI accepts."""
    p = flatten(name, profiles)
    p["inherits"] = name
    p["from"] = "user"
    p["name"] = name
    p.pop("instantiation", None)
    p[SETTINGS_ID[kind]] = name
    return p


def main() -> None:
    vendor_dir, out_dir, *names = sys.argv[1:]
    profiles = load_all(pathlib.Path(vendor_dir))
    out = pathlib.Path(out_dir)
    out.mkdir(parents=True, exist_ok=True)
    for kind, name in zip(("machine", "process", "filament"), names):
        p = flatten_for_cli(kind, name, profiles)
        (out / f"{kind}.json").write_text(json.dumps(p, indent=1), encoding="utf-8")
        print(f"{kind}: {name} ({len(p)} keys)")


if __name__ == "__main__":
    main()
