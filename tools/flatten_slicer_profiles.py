#!/usr/bin/env python3
"""Flatten OrcaSlicer's Anycubic system profiles for the command-line slicer.

Every "inherits" chain is merged parent-first into one complete JSON per profile. The result has
an empty "inherits", which OrcaSlicer's CLI (2.5+) takes as-is instead of looking the preset up in
its own bundle (src/OrcaSlicer.cpp, resolve_preset).

The CLI also validates every value and refuses a few that OrcaSlicer's own Anycubic profiles
contain (see fix_for_cli); those are corrected here without changing what gets printed.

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


def _border_only(exclude: list, area: list) -> bool:
    """True when an exclusion polygon is an outer and an inner rectangle drawn as one outline: a thin
    border around the bed (Kobra 3). As one polygon it covers the whole bed, so nothing could print."""
    def box(points):
        coords = [tuple(float(c) for c in point.split("x")) for point in points]
        xs, ys = [x for x, _ in coords], [y for _, y in coords]
        return min(xs), min(ys), max(xs), max(ys)
    try:
        return len(exclude) >= 8 and box(exclude) == box(area)
    except (ValueError, AttributeError):
        return False


def fix_for_cli(kind: str, p: dict) -> dict:
    """Corrects values in OrcaSlicer's Anycubic profiles that its CLI refuses (checked with 2.5.3).

    - retraction_distances_when_cut must be 10-18 even when long retraction on cut is off; the
      Anycubic profiles set 0 with the feature off. Off means the value is never used, so 18 (the
      default) prints the same.
    - "nil" in filament_flush_temp means "not set for this nozzle variant"; the CLI validates it as
      a number. 0 is the option's own default (use the nozzle temperature).
    - A bed exclusion that is only a border drawn as one outline excludes the whole bed (Kobra 3).
      It's dropped; arranging keeps models clear of the bed edge anyway.
    """
    if kind == "machine":
        cut = p.get("retraction_distances_when_cut")
        if isinstance(cut, list) and any(not 10 <= _number(value, 18) <= 18 for value in cut):
            p["retraction_distances_when_cut"] = [str(min(max(_number(value, 18), 10), 18)).rstrip("0").rstrip(".")
                                                  if _number(value, 0) else "18" for value in cut]
        if _border_only(p.get("bed_exclude_area") or [], p.get("printable_area") or []):
            p["bed_exclude_area"] = []
    if kind == "filament":
        flush = p.get("filament_flush_temp")
        if isinstance(flush, list) and "nil" in flush:
            p["filament_flush_temp"] = ["0" if value == "nil" else value for value in flush]
    return p


def _number(value, default):
    try:
        return float(value)
    except (TypeError, ValueError):
        return default


def flatten_for_cli(kind: str, name: str, profiles: dict[str, dict]) -> dict:
    """One complete profile in the shape the CLI accepts: flattened, with no inherits."""
    p = flatten(name, profiles)
    p["inherits"] = ""
    p["from"] = "User"
    p["name"] = name
    p.pop("instantiation", None)
    p[SETTINGS_ID[kind]] = name
    return fix_for_cli(kind, p)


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
