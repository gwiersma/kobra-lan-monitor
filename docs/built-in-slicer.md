# Built-in slicer

The optional slicer runs [OrcaSlicer](https://github.com/OrcaSlicer/OrcaSlicer) headless with its Anycubic printer, process and filament profiles, so you can slice STL, STEP and 3MF files straight into the print queue. It runs on amd64 and arm64. To deploy it, see [Docker](installation.md#with-the-built-in-slicer) or [Kubernetes](installation.md#kubernetes-helm).

**When the slicer is on.** The app setting `Slicer__Enabled` decides:

| Value | Slicer function |
| --- | --- |
| `auto` (default) | On when the app runs on amd64 or arm64, off otherwise. |
| `true` | Always on. Use this when the slicer runs on another machine or node. The Helm chart sets this. |
| `false` | Always off. |

The slicer must also be reachable on `Slicer__Url`. Without a reachable slicer, **Queue** hides the slice controls.

**Choosing profiles.** The first time **Queue** finds the sidecar, it asks which Anycubic profiles this printer uses:
- the printer model, suggested from the printer's name;
- one or more nozzles;
- the process profiles (layer heights), with the *Standard* ones ticked by default;
- the filament profiles, with Anycubic's own filaments for that nozzle ticked by default.

Only profiles OrcaSlicer lists as selectable and that suit the chosen nozzles are offered. The image only offers printers whose profiles sliced when it was built: the Kobra 3, Kobra 3 V2, Kobra 3 Max, Kobra S1, Kobra S1 Max, Kobra X and most other current Anycubic models. The old Kobra Max, Kobra Plus, Vyper and Predator profiles don't slice in OrcaSlicer's command line and aren't offered. You can choose **Set up later**, and change the choice at any time with **Choose profiles**. Each printer keeps its own choice.

**Slicing.** Use **Choose model** on **Queue**:
- **STL or STEP** (`.step`/`.stp`) slices with the printer, process and filament profile you pick from your selection. The app remembers the last combination per printer. Without a selection, a fixed default is used (Kobra 3 Max, 0.4 mm nozzle, 0.20 mm Standard, Anycubic PLA), so choose your profiles first. STEP models are meshed with Gmsh first.
- **A 3MF project** slices with its own saved settings. Choose one plate or **All plates**: every plate becomes its own queue job. When the app knows the active printer's model, a project for another model asks for confirmation first. Mesh-only 3MF files must be saved as a project or exported to STL. Projects with post-processing scripts are refused.
- **A sliced `.gcode.3mf`** goes straight into the queue, one job per plate. That also works without the slicer, via **Add G-code to queue** or the OctoPrint-compatible `/api/files/local`.

Models can be up to 100 MB. Slice jobs run one at a time. The resulting G-code goes to the selected printer's queue, but does not print by itself: it says *Needs your OK*. The slice card then shows a preview: a thumbnail, the estimated time, the layer count and the filament used per filament (length and weight). **OK to print** puts it in line; it then waits its turn and for a clear plate ([From file to print](queue.md#from-file-to-print)). **Discard** removes it, and **Layers** opens a layer viewer in the browser (isometric or top view, works on a phone). If the sidecar's profile bundle no longer has a profile you selected, **Queue** says so.

**Thumbnails.** OrcaSlicer's command line can't render thumbnails (no OpenGL), so for G-code without an embedded thumbnail the app renders one from the toolpath. It uses each tool's filament colour when the G-code provides it. This also applies to G-code uploaded from other slicers.

**Importing profiles.** In **Choose profiles → Imported profiles**, **Import profiles** takes printer, process or filament profiles exported from OrcaSlicer: a single `.json` file, or a `.zip` such as a preset bundle. A profile must be based on an Anycubic profile in the sidecar's bundle. The sidecar checks it, and refuses unknown base profiles, post-processing scripts, settings of the wrong type and profiles that suit none of the printers. Settings OrcaSlicer doesn't know are ignored and listed. Imported profiles appear in the profile lists marked *imported*. They are kept in `/app/data/slicer-imports` as exported, so they survive app and sidecar updates, and are applied on top of the current version of their base profile each time you slice. **Delete** removes one; printers then stop offering it.

An imported printer profile offers every process and filament profile that suits its base. The printer model stays that of the base. The printer’s address, API key and login that OrcaSlicer puts in the export are not stored. Its start and end G-code run on your printer as they are, so only import printer profiles that you trust.

**Slice options.** **Options** changes the most-used settings on top of the chosen profile for STL and STEP: layer height, walls, top and bottom layers, infill density and pattern, supports (on/off, normal or tree, build plate only), brim type and width, and auto-orient. The model always goes to the middle of the bed. Empty fields keep the profile's value, which is shown greyed out. **Save preset** stores the current options under a name, shared by all printers (in `settings.json`). 3MF projects keep their own settings and their place on the plate, so options don't apply to them.

**Custom profiles.** **Edit profile** saves changed JSON settings under your own name, in `/app/data/slicer-profiles`. A custom profile replaces the chosen profiles for STL and STEP, and the project settings for a 3MF.

**Updates.** At startup and every 24 hours the slicer checks OrcaSlicer's GitHub releases (`api.github.com` and `raw.githubusercontent.com`). **Queue** shows when a newer OrcaSlicer, with its Anycubic profile version, is available. It arrives with a newer slicer image. Set `PROFILE_CHECK_INTERVAL_SECONDS=0` on the slicer to turn the check off.

**Troubleshooting.**
- If the slice controls are missing, check `Slicer__Enabled` and the slicer's logs.
- If the slicer is killed, reduce model complexity or raise its memory limit.
- For a timeout on a multi-plate project, slice one plate at a time.

**Bundled version and source.** The slicer image bundles the official OrcaSlicer 2.5.3 AppImage for its architecture, unpacked unchanged in `/opt/orca`, and the Anycubic profiles from the OrcaSlicer source at the same release ([`v2.5.3`](https://github.com/OrcaSlicer/OrcaSlicer/tree/v2.5.3), commit `40c0512`). OrcaSlicer is licensed under the GNU AGPL v3; the license and a source notice with the exact commit are in `/usr/share/doc/kobra-slicer/` in the image. The build checks each AppImage against the SHA-256 GitHub publishes for it. The MIT-licensed adapter and the [image build files](../docker/slicer/) are in this repository.

**Compared to Anycubic Slicer Next.** Earlier versions bundled Anycubic Slicer Next, which only exists for amd64. OrcaSlicer runs on both architectures and has Anycubic profiles for the current Kobra printers. A G-code sliced by the image matches what OrcaSlicer itself produces with the same profiles (the build checks this). Profiles exported from Slicer Next can still be imported when their base profile also exists in OrcaSlicer.
