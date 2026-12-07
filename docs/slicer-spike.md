# Slicer spike (#20): headless slicing in a container

> **Superseded (1.0.0):** the slicer image now bundles OrcaSlicer 2.5.3 for amd64 and arm64. Its
> Anycubic profiles come as JSON from the OrcaSlicer source at the release commit, and a few values
> its command line refuses are fixed while flattening (`tools/flatten_slicer_profiles.py`). The build
> checks that the result slices exactly like OrcaSlicer's own preset resolution
> (`docker/slicer/check_profiles.py`). The findings below are about Slicer Next 2.0.0.7 and OrcaSlicer
> with Slicer Next's profiles.

Date: 06/12/2026. Host: x86-64, 8 cores, Fedora 44, Docker. Every run was limited to 4 CPUs
(`--cpus 4`) and had no network (`--network none`).

## Decision

- **Slicer:** Anycubic Slicer Next itself, from the official Ubuntu 24.04 `.deb`, not the
  OrcaSlicer CLI. The `.deb` provides the software and the official Anycubic profiles in one
  package. It is fetched at build time from Anycubic's apt repository and checked against the
  SHA256 in its package index, the same way as
  [anycubic-slicer-flatpak](https://github.com/gwiersma/anycubic-slicer-flatpak).
- **amd64 only.** Anycubic publishes no arm64 build, and arm64 was dropped as a requirement.
- **No xvfb, no display, no GPU.** `--slice` runs with nothing but the libraries the `.deb`
  depends on.
- **Own thin wrapper, not `AFKFelix/orca-slicer-api`.** That image is OrcaSlicer-based, and
  OrcaSlicer doesn't accept the Anycubic profiles without workarounds (see below). The wrapper only
  needs to:
  1. flatten profiles;
  2. run the CLI;
  3. read `result.json` and the G-code.

## Image

`docker/slicer/Dockerfile`:
- based on `ubuntu:24.04` plus the `.deb` and its apt dependencies (WebKitGTK 4.1, GTK 3, GLU, GStreamer);
- **1.06 GB**;
- Slicer Next **2.0.0.7**, profile bundle **1.3.2611.15**;
- runs as a non-root user (1654).

```
docker build -t kobra-slicer -f docker/slicer/Dockerfile .
docker run --rm --network none -v "$PWD":/work -w /work \
  --entrypoint /usr/bin/AnycubicSlicerNext kobra-slicer \
  --slice 0 --arrange 1 \
  --load-settings "p/machine.json;p/process.json" --load-filaments p/filament.json \
  --outputdir out model.stl
```

Output in `out/`: `plate_1.gcode`, `plate_1.gcode.metadata` and `result.json`. In `result.json`,
`return_code` 0 with `"error_string": "Success."` means success; each plate gets `sliced_time`
and `triangle_count`.

## Profiles

The CLI needs flattened profiles, made with `tools/flatten_slicer_profiles.py`:
- **merge:** each `inherits` chain is merged parent-first;
- **`inherits`:** must then be the profile's own system name, otherwise the CLI stops with
  "process not compatible with printer" (exit 239);
- **other keys:** `from` = `user`, and `*_settings_id` = the name.

All keys of the Kobra 3 Max machine, process and filament profiles are accepted:
- machine (126 keys);
- process "0.20mm Standard" (283 keys);
- filament "Anycubic PLA" (106 keys).

## Measurements (amd64)

`/usr/bin/time -v` inside the container:

| Model | Triangles | Wall time | Peak RSS | Print time | Filament |
|---|---|---|---|---|---|
| 20 mm cube (STL) | 12 | 0.1 s | 104 MB | 16m 21s | 3.12 g |
| 3DBenchy (STL) | 225,154 | 3.1 s | 221 MB | 44m 43s | 10.80 g |
| Benchy project 3MF, **without** `--load-settings` | 225,154 | 3.3 s | 228 MB | 44m 43s | 10.80 g |
| 3DBenchy scaled 3× (STL) | 225,154 | 9.1 s | 433 MB | 6h 37m 33s | 144.38 g |

Kobra 3 Max 0.4, 0.20mm Standard, Anycubic PLA.

## Comparison with the desktop slicer

The same Benchy and the same flattened profiles, sliced by the installed Slicer Next desktop
app. That is the flatpak, which was also 2.0.0.7 at the time of the test, run through its CLI:
- **Print time and filament:** identical, 44m 43s and 10.80 g.
- **G-code:** identical line for line (131,717 lines); only the "generated on" timestamp differs.

The container therefore produces exactly what the desktop slicer produces. The ±5% criterion holds with 0% difference.

## Pitfalls found

1. **Bare mesh 3MF:** a 3MF without plates or project settings segfaults the CLI (exit 139) right after "got plate count 0". An example is `handy_models/3DBenchy.3mf`, which contains only `3dmodel.model`.
   - Project 3MFs with plates load fine.
   - Fix for #23: detect it, and convert to STL/mesh first or let the app build a project.
2. **`--scale`:** broken. It segfaults with `--arrange 1` and hangs without it. Scaling has to be done by the app on the mesh itself.
3. **No thumbnails** in headless G-code (no OpenGL). For #26: render one ourselves, or read the thumbnail from the 3MF.
4. **Slicer Next writes a temp copy of the model** to `/tmp/anycubicslicer_model/…`. A read-only root filesystem therefore needs a writable `/tmp`.

## OrcaSlicer 2.5.3 with the Anycubic profiles (comparison)

The official AppImage (`OrcaSlicer_Linux_AppImage_Ubuntu2404_V2.5.3.AppImage`, sha256
`9f267beb…b89a`) runs headless as well, but with Slicer Next's profiles it fails step by step:
1. **Missing libraries:** it needs `libSM`/`libICE` on top of the Slicer Next dependencies, and links against FFmpeg 7 libraries that Ubuntu 24.04 doesn't have.
2. **Data directory:** it needs a `--datadir` with a `system` folder.
3. **`inherits`:** it resolves `inherits` against its *own* Anycubic bundle, giving "Preset was not found in the loaded bundle". The Anycubic names differ.
4. **Out of range:** without `inherits`, it rejects `retraction_distances_when_cut: 0` ("not in range [10, 18]").
5. **Exclusion area:** after fixing that, arranging fails with "too close to exclusion area".

Each step needs another Anycubic-specific workaround, and the result would still not be what Slicer Next produces. That settles it: OrcaSlicer is not worth it here.

## Not verified

- **Printing on the printer:** I didn't send the container G-code to the real printer. It is identical to the desktop slicer's G-code, which the printer accepts.
- **A 3MF project saved from the desktop GUI.** Tested with a project 3MF exported by the CLI (`--export-3mf`), which has the same structure: plates, `project_settings.config`.
- **arm64:** out of scope by decision.

## Licence

The `.deb` ships `/usr/LICENSE.txt`, which is the **GNU AGPL v3** (Slicer Next is an OrcaSlicer/Bambu
Studio fork). Publishing a built image is therefore allowed, as long as the AGPL obligations are met:
- licence text included;
- source offer: a link to Anycubic's published source for that version.

The Anycubic trademarks, and any bundled non-AGPL parts, still need a check; that is #28. The
Dockerfile downloads the `.deb` at build time, so this repo itself contains no Anycubic files.
