# Kobra LAN Monitor

A self-hosted web app for Anycubic Kobra printers (Kobra 3 / S1 generation) with an ACE Pro. It talks to the printer directly over your own network, using the same local LAN protocol as Anycubic Slicer Next. No cloud account, no Anycubic app, no relay.

## Features

Monitor print progress, temperatures and camera feeds, browse printer files and time-lapses, and control prints from your phone or desktop. Queue jobs from OrcaSlicer with per-job bed leveling, resonance compensation, flow calibration and ACE drying. Upload G-code from OctoPrint-compatible slicers, or slice STL, STEP and 3MF files with the built-in OrcaSlicer. Preview toolpaths in 3D and inspect individual layers before printing. Draw a camera detection zone so the queue can flag small objects on the build plate and tell you why a job is waiting. See remaining filament and humidity on the ACE card, use drying presets for ACE Pro and ACE 2 Pro, and map or sync filament slots. Integrate with Home Assistant through MQTT discovery or automate through the REST API. Run on Docker (amd64 or arm64) or Kubernetes with Helm, and use local login or OpenID Connect.

![Kobra LAN Monitor dashboard, live mid-print](docs/dashboard-screenshot.png)

**Contents:** [Quick start](#quick-start) · [Dashboard](#dashboard) · [ACE Pro](#ace-pro) · [Print queue](#print-queue) · [Printing from your slicer](#printing-from-your-slicer) · [Built-in slicer](#built-in-slicer) · [Home Assistant](#home-assistant-mqtt-discovery) · [REST API](#rest-api) · [Login options](#login-options) · [Installation](#installation) · [Advanced tab](#advanced-tab) · [Limitations](#known-limitations)

## Supported printers

| Printer | Status |
|---|---|
| Kobra S1 Max with ACE Pro (model 20029) | Used daily with this app: status, camera, queue, ACE, drying, plate check. |
| Kobra 3 Max | Where the project started. The original protocol work was done on it. |
| Kobra 3, Kobra S1 | Same protocol family, but not tested. |

The printer must be reachable on your network in **LAN mode** (the connection Slicer Next uses). The app needs these ports on the printer: `18910` (handshake, control and uploads), `9883` (MQTT over TLS) and `18088` (camera).

## Quick start

With Docker:

```sh
docker run -d --name kobra-lan-monitor -p 8899:8899 -v kobra-data:/app/data ghcr.io/gwiersma/kobra-lan-monitor:latest
```

1. Open `http://<host>:8899`.
2. Fill in the setup form: your printer's IP address, and a username and password for this app (not your Anycubic account).
3. The dashboard connects and shows the printer. That's it.

For the built-in slicer, Kubernetes and single sign-on, see [Installation](#installation). The monitor runs only as a container (Docker or Kubernetes); there is no Windows installer.

**How the connection works.** Every session does its own live handshake with your printer's IP to get printer-specific credentials, then connects over mutual-TLS MQTT, the same way the official apps do. Nothing in this repo embeds Anycubic's shared secrets.

## Dashboard

The **Home** tab shows everything about the active printer:

- **Status:** state, progress, layer, time elapsed and remaining, the file and its thumbnail. The title shows the printer's own model (for example *Kobra S1 Max*).
- **Print card buttons:** **Pause** turns into **Resume** while paused (it shows *Pausing…* / *Resuming…* in between), and **Stop** ends the print after a confirmation.
- **Camera:** a live MJPEG stream with its own Start/Stop. You can use a separate network (RTSP) camera per printer instead of the onboard one, and rotate the picture by 90/180/270°. The onboard video sometimes drops when several apps have the camera open, which a separate camera avoids.
- **Controls:** light on/off, nozzle and bed temperature, fan speed and print speed mode (Silent, Standard, Sport), also mid-print. The light can't be dimmed; the printer only supports on/off.
- **Material (ACE):** see [ACE Pro](#ace-pro).
- **Files:** the printer's own storage and USB: browse folders, preview thumbnails, upload from your computer, delete, and start a print from a file.
- **Queue banner:** when the queue waits for the plate, a **Plate is clear** button appears on the dashboard too.
- **Multiple printers:** add, rename and switch printers from the nav bar. One printer is connected at a time; switching reconnects.
- **Theme:** Auto (follows your OS), Light or Dark.

## ACE Pro

### What you see

Per ACE unit, on the dashboard's **Material (ACE)** card:
- The four slots with **colour and material**, and which slot is feeding. The spool icon shows the **percentage remaining** when the ACE reports it.
- **Temperature and humidity** of the unit, for example *27 °C · 21% humidity*.
- Spools **without RFID** show no remaining percentage instead of a misleading 0%: the printer doesn't know how much is left on them. Colour and material are whatever was set for the slot on the printer or in Slicer Next.

### Drying

Choose a **Material** to fill in the preset, or pick **Custom** to set a temperature from 35 °C up to the unit's limit and a time from 1 to 24 hours. ACE Pro is limited to 55 °C and ACE 2 Pro to 65 °C. If the printer does not identify the model, the app uses 55 °C. When several materials are loaded, the lowest preset temperature is suggested. [ACE Pro manual](https://wiki.anycubic.com/%E5%90%84%E6%9C%BA%E5%9E%8B%E8%AF%B4%E6%98%8E%E4%B9%A6/k3c/anycubic_kobra_3_combo_user_manual-en-v1.7.pdf#page=22) · [ACE 2 Pro specifications](https://store.anycubic.com/products/ace-2-pro)

| Preset | ACE Pro | ACE 2 Pro | Time |
|---|---|---|---|
| PLA | 45 °C | 45 °C | 6 h |
| PETG / PET | 55 °C | 60 °C | 8 h |
| TPU | 50 °C | 50 °C | 8 h |
| ABS | 55 °C | 65 °C | 8 h |
| ASA | 55 °C | 65 °C | 8 h |
| PA (nylon) | 55 °C | 65 °C | 12 h |
| PC | 55 °C | 65 °C | 12 h |
| PVA / BVOH | 50 °C | 50 °C | 10 h |
| HIPS | 55 °C | 55 °C | 8 h |

These are starting points within the unit's range. Some materials benefit from higher drying temperatures. Follow the filament maker's instructions when drying material outside the ACE. [Anycubic drying guidance](https://wiki.anycubic.com/en/fdm-3d-printer/ace-pro/ace-pro-dryerguide)

The presets are also available as `GET /api/drying/presets`, and as **Drying preset** / **Start drying** in [Home Assistant](#home-assistant-mqtt-discovery).

### Mapping filaments to slots

For a queued job, **Slots** chooses which ACE slot feeds each filament of the G-code. The app suggests a mapping from the live ACE status: a loaded slot with the same material first, then the closest colour. It warns when a slot holds another material, is empty or isn't reported, and the mapping is sent along with the print start. See [Print queue](#print-queue) for the details.

### Syncing the ACE to your slicer

- **Anycubic Slicer Next** syncs with the printer itself, as usual. The app doesn't change that.
- **OrcaSlicer 2.5+** can read the ACE slots from this app: see [OrcaSlicer: sync the ACE slots](#orcaslicer-sync-the-ace-slots).

## Print queue

The **Queue** tab holds a list of print jobs per printer, like OctoPrint's queue. Jobs come from your browser (phone included), from your slicer, or from the built-in slicer. The app stores the G-code itself and only uploads a job to the printer when it's that job's turn.

### The plate rule

**A print never starts until you confirm the build plate is clear.** After every print, and after the app restarts, the queue waits until you press **Plate is clear** (on the Queue tab, the dashboard banner, in Home Assistant or through the API). Only then does the next job upload and start. A print you start outside the queue (file browser, Slicer Next) counts too: the queue waits until it's done and you've confirmed the plate.

The printer's state names aren't documented. The queue only starts a job from a state it knows means "idle", and logs any state it doesn't recognise instead of guessing.

### Camera check of the plate

The camera helps with the plate rule; it doesn't replace it.

1. When you confirm the plate is clear, the app takes a camera picture of the empty plate. That's the reference.
2. After the next print, once the printer is idle, it takes another picture and compares the plate area with the reference.
3. Next to **Plate is clear** you see the picture and the result: *The camera sees an empty plate*, *The camera still sees something on the plate*, or *could not check*. **Check again** takes a new picture.
4. If the camera sees an object while a job is waiting, the Queue tab shows **Build plate issue**. Remove the object, then select **Plate is clear**. The app asks for confirmation if the camera's latest picture still shows an object.

Under **Camera check and calibration…** (on the plate card of the Queue tab, always there) you can:
- turn the check off;
- **Calibrate camera** once (see below);
- under **Detection zone**, choose **Draw zone** and tap around the build plate. After calibration you draw on an overlay of the plate at its highest and lowest position: draw the zone so it covers the plate at every height, then slide through the heights to check it. The check uses only the area inside the outline. Choose **Use rectangle** to set the area with percentages instead.
- set the **sensitivity** (1–10). At the default 5 the camera looks for both concentrated changes from small objects and changes across the plate. Raise it for faint parts, or lower it if light changes cause false alarms;
- take a new picture of the empty plate;
- let an empty plate **continue automatically**. This is off by default: a thin or transparent part can look like an empty plate, so only turn it on once the check has been right for a while.

The check analyses a 640 × 480 greyscale image to retain detail from thin objects. It can recover that detail from an existing reference picture. The check uses the live-view camera and its rotation settings. The printer's own camera is switched off after the check unless someone is watching it.

The camera can align a shifted build plate before comparing it with the empty reference. Alignment needs matching features across the plate and the whole detection zone in view. Keep the empty reference and detection zone at a repeatable plate position if the camera cannot match the plate at its full travel.

The printer lowers the plate after a print, by an amount that depends on the print. Each picture of the empty plate therefore records the plate height. A check reads the plate height from the printer and compares with the one picture taken nearest that height (within 2 mm). If there is none, the check says the plate is at another height instead of reporting an object; confirm the plate is clear once and the app remembers that height too. The comparison allows the whole picture to be up to about 2 pixels off, because a plate a fraction of a millimetre higher or lower looks slightly shifted.

#### Calibration

**Calibrate camera…** takes a picture of the empty plate at every millimetre of its travel, so every check finds a picture at its height (at most 0.5 mm away). The printer moves the plate up to 2 mm below the nozzle, then down to its lowest point and back to where it was. **Before you start, make sure the plate is empty and nothing is above or under it**: anything in the way can damage the build plate or the printer. The dialog asks you to confirm that.

- It takes about half an hour. The queue starts no print and manual moves are refused meanwhile. **Stop calibration** stops it at any time; the plate then stays where it is.
- Every move is checked against the height the printer reports. Anything unexpected (no answer, a move of the wrong size) stops the calibration. The pictures from an earlier calibration are kept until a new one finishes.
- A finished calibration resets the detection zone to the whole picture, because a zone drawn at one height misses the plate at others. Draw it again on the overlay.
- Calibrate again after moving the camera. **The plate is empty now: new reference** replaces only the picture at the current height once the camera is calibrated; without a calibration it forgets the pictures at other heights.

### Managing jobs

- **Add:** **Add G-code to queue** takes `.gcode` and `.gcode.3mf` files (one job per plate).
- **On hold:** jobs from a slicer's plain *Upload* or the built-in slicer wait on hold. **Release** puts them in line.
- **Order:** move waiting jobs up or down with the arrows.
- **Copies:** print a job several times with − / +. Every copy needs its own **Plate is clear**.
- **Start options** cover auto-leveling, resonance compensation, flow calibration, and ACE drying before or during printing. A job's **On** or **Off** choice overrides the monitor's printer defaults. If a job inherits a setting whose default is **Not sent**, the monitor omits that option from the start command and the printer decides. During-print drying starts once the printer reports that the job is printing. It uses the chosen material preset and duration, or selects them from the loaded ACE materials and preset times.
- **Pause:** **Pause queue** stops new jobs from starting; a running print continues. **Clear queue** removes every waiting and held job of the active printer after a confirmation.
- **When something goes wrong:** if a print fails or is cancelled, or the upload or start fails, the job is marked failed and **the queue pauses**. Nothing else starts until you press **Resume queue**. **Retry** puts the failed job back at the front and keeps the copies that already printed.
- **History:** failed jobs are shown by default; **Show completed prints** adds the successful ones with their time and duration. **Print again** queues one again. Deleting a job from history also deletes its stored G-code.

### ACE slots per job

**Slots** chooses which ACE slot feeds each filament of a job:
- The app suggests a slot from the live ACE status: a loaded slot with the same material first, then the closest colour.
- It warns when a slot holds another material, is empty, or isn't reported.
- Multi-colour G-code without a saved choice uses the suggestion. Single-colour G-code starts without a mapping, unless you save one.
- A start is refused, and the job marked failed, when a mapped slot is empty or missing, because the printer would refuse it too.
- The mapping is sent with the print start (`ams_settings`). The message format comes from community captures (Rinkhals, Kobralink, kobracontrol). A spool holder next to an ACE (Kobra X) isn't supported.

## Printing from your slicer

The app speaks the small part of the OctoPrint API that slicers use for network upload, and (for OrcaSlicer) the part of Moonraker's API that syncs filament. Both use the same **slicer API key**.

**Get a key:** on the **Queue** tab, press **Generate API key**. It's shown once and copied to your clipboard; generate a new one if you lose it. The key can only upload and put jobs in line. It can't control the printer, and it works the same in every login mode.

### Which slicer, which route

| Slicer | Upload to the queue | ACE filament sync |
|---|---|---|
| OrcaSlicer 2.5+ | Moonraker (below) or Octo/Klipper | Yes, through Moonraker |
| OrcaSlicer (older), PrusaSlicer, Cura | Octo/Klipper / OctoPrint | No |
| Anycubic Slicer Next | No network upload to this app: export the G-code and add it on the Queue tab | Its own sync with the printer |
| Any (STL/STEP/3MF) | The [built-in slicer](#built-in-slicer) on the Queue tab | Slot mapping per job |

### OctoPrint upload (OrcaSlicer, PrusaSlicer, Cura)

1. Open the printer's network connection settings and choose host type **Octo/Klipper** (called OctoPrint in some slicers):
   - **OrcaSlicer:** the **Connection** button next to the printer selector (Wi-Fi icon) → Host type `Octo/Klipper`, Hostname `http://<host>:8899` (or your HTTPS address), API Key: your key. Press **Test**.
   - **PrusaSlicer:** Printer settings → Physical printer → Host type `OctoPrint`, same address and key.
   - **Cura:** the OctoPrint Connection plugin, same address and key.
2. After slicing:
   - **Upload** puts the job in the queue **on hold**. Tap **Release** on the Queue tab when you want it in line.
   - **Upload and Print** puts it in line straight away. It still waits for an idle printer and a clear plate.

**Anycubic Slicer Next** can't add an OctoPrint connection: version 2.0.0.7 still contains the code, but the Connection button isn't shown for Anycubic printers. Use **Export G-code / plate sliced file** and add the file on the Queue tab, or upload the model to the built-in slicer.

From a script:

```
curl -H "X-Api-Key: <key>" -F file=@model.gcode -F print=true http://<host>:8899/api/files/local
```

### OrcaSlicer: sync the ACE slots

OrcaSlicer 2.5 and later can read the ACE slots through the monitor's Moonraker-compatible API. Choose the built-in **Moonraker** agent with the steps below, or use the [**Kobra LAN Monitor** agent](#orcaslicer-send-calibration-choices-with-the-print) for ACE sync and per-job print options in the same preset.

1. Turn on printer agents: **Preferences → Developer → Use printer agents instead of print hosts**, then restart OrcaSlicer. Without this the **Printer Agent** setting doesn't exist.
2. Switch to **Advanced** mode, open the printer settings (**Basic information → Advanced**) and set **Printer Agent** to `Moonraker`. This is not the *Moonraker (Klipper)* host type in the connection dialog: that one only uploads and doesn't sync filaments.
3. Connect the printer: the app's address (for example `kobra.example.com` on port 443 with HTTPS, or `http://<host>:8899`) and your slicer API key in the API key / password field.
4. On the **Prepare** tab, use the filament **Sync** button. Each ACE slot becomes a filament with its material and colour; a slot that isn't ready comes through empty. Slots are numbered across units: unit 1 is slots 1–4, unit 2 is 5–8.
   - The printer only reports the material (and doesn't pass on NFC/RFID data for most spools), so the brand is a setting on the **Queue** tab: **ACE filaments in OrcaSlicer**. With *Anycubic presets* (the default) a PETG slot syncs as *Anycubic PETG*; with *Generic presets* as *Generic PETG*. Materials without an Anycubic preset in OrcaSlicer always sync as Generic.
5. **Send** puts the job on hold in the queue; **Print** puts it in line. Both wait for a clear plate.

To check the app side without OrcaSlicer:

```
curl -H "X-Api-Key: <key>" "http://<host>:8899/server/database/item?namespace=lane_data"
```

This should list one lane per ACE slot. The app only answers what OrcaSlicer needs: `/server/info`, `/printer/objects/query`, the `lane_data` namespace, `/server/files/upload` and the print-start command `SDCARD_PRINT_FILE`. Other G-code such as pause or cancel is refused, and there's no websocket, so OrcaSlicer's live status panel stays empty. The setting names above are from OrcaSlicer 2.5.3.

### OrcaSlicer: send calibration choices with the print

The [Kobra LAN Monitor printer agent](integrations/orcaslicer/kobra_lan_monitor.py) is an experimental desktop plugin for queuing jobs with calibration and drying settings. It requires OrcaSlicer 2.5.3 or later and Kobra LAN Monitor 1.2.0 or later. The monitor advertises support as `kobra_start_options` in its `/server/info` response.

1. Download the agent from [GitHub Releases](https://github.com/gwiersma/kobra-lan-monitor/releases). To try changes ahead of a release, use the [agent file from the repository](integrations/orcaslicer/kobra_lan_monitor.py). In OrcaSlicer's **Plugins** menu, choose **Install local plugin** and select the file. Enable the plugin and allow its requested access to temporary sliced projects and background threads.
2. Under **Preferences → Developer → Experimental Features**, enable **Use printer agents instead of print hosts**.
3. In the printer preset, set **Basic information → Advanced → Printer Agent** to **Kobra LAN Monitor**. Set the print host to the monitor's URL and enter the monitor's **slicer API key**.
4. Allow the plugin to access the monitor's URL. If you set or change the address after enabling the plugin, add the URL under **Plugins → Permissions → Network access**. In the **Device** tab, select the entry marked **(queue)** to connect it.
5. In OrcaSlicer's **Print** dialog, choose **Auto Bed Leveling** and **Flow Dynamics Calibration**. **On** and **Off** apply to this job. **Auto** uses the monitor's printer default. Agent 0.2.5 adds **Auto** to the bed leveling menu and **Resonance compensation** to **Kobra LAN Monitor · Print options**, with **Printer default**, **On** and **Off** choices.
6. In **Kobra LAN Monitor · Print options**, choose **Before printing** or **During printing** to set a material preset and an optional duration of 1–24 hours. Leave the duration blank to use the preset time. Choose **Add to queue** to save the settings with the job, even while the printer is busy. **Send** uploads a job on hold.

The monitor starts the first queued job automatically when the printer is idle, the queue is running, and the build plate has been confirmed clear. Confirm it with **Plate is clear** on the monitor's **Queue** tab or enable automatic confirmation in the camera plate check. **During printing** requires Kobra LAN Monitor 1.2.1 or later, which advertises `kobra_dry_during` in `/server/info`.

The material and time controls require Kobra LAN Monitor 1.3.0 and agent 0.2.4 or later. When you select a preset or override the time with **Before printing**, the monitor runs the ACE drying cycle before it sends the print to the printer.

With agent 0.2.5, Orca shows **Build plate issue** when you add a job and the latest camera check for the current queue wait found an object:

> Job queued due to an object on the build plate. Please remove the object, then select “Plate is clear” on the Queue tab in Kobra LAN Monitor.

Orca can also notify you if the camera detects an object after the upload, while a job is waiting. That requires agent 0.2.5 and a monitor build that includes `kobra_queue` in the response to `/printer/objects/query?kobra_queue`.

If OrcaSlicer reports **Synchronizing device information timeout** or **Insert storage or free up space before printing**, open the active printer preset and confirm that **Printer Agent** is set to **Kobra LAN Monitor**. Installing the plugin only adds it to the list of agents. OrcaSlicer's built-in **Moonraker** agent still tries to synchronize over a WebSocket. If the same monitor address is already saved under another agent in OrcaSlicer, remove that device entry in OrcaSlicer, then select the saved preset again.

In **Prepare**, use the filament **Sync** button to read the ACE slots, materials and colours through the **Kobra LAN Monitor** agent. The **Print** dialog also requests the slot information for filament mapping. The agent sends only the selected plate of a sliced 3MF and keeps the original G-code. For the agent interface and permissions, see the [OrcaSlicer Printer Agent documentation](https://github.com/orcaslicer/orcaslicer/wiki/printer_agent).

## Built-in slicer

The optional slicer runs [OrcaSlicer](https://github.com/OrcaSlicer/OrcaSlicer) headless with its Anycubic printer, process and filament profiles, so you can slice STL, STEP and 3MF files straight into the print queue. It runs on amd64 and arm64. To deploy it, see [Docker](#with-the-built-in-slicer) or [Kubernetes](#kubernetes-helm).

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

Models can be up to 100 MB. Slice jobs run one at a time. The resulting G-code joins the selected printer's queue **on hold**. The slice card then shows a preview: a thumbnail, the estimated time, the layer count and the filament used per filament (length and weight). **Add to queue** releases it, after which it follows the **Plate is clear** rule. **Discard** removes it, and **Layers** opens a layer viewer in the browser (isometric or top view, works on a phone). If the sidecar's profile bundle no longer has a profile you selected, **Queue** says so.

**Thumbnails.** OrcaSlicer's command line can't render thumbnails (no OpenGL), so for G-code without an embedded thumbnail the app renders one from the toolpath. It uses each tool's filament colour when the G-code provides it. This also applies to G-code uploaded from other slicers.

**Importing profiles.** In **Choose profiles → Imported profiles**, **Import profiles** takes process or filament profiles exported from OrcaSlicer: a single `.json` file, or a `.zip` such as a preset bundle. A profile must be based on an Anycubic process or filament profile in the sidecar's bundle. The sidecar checks it, and refuses unknown base profiles, printer profiles, post-processing scripts, settings of the wrong type and profiles that suit none of the printers. Settings OrcaSlicer doesn't know are ignored and listed. Imported profiles appear in the profile lists marked *imported*. They are kept in `/app/data/slicer-imports` as exported, so they survive app and sidecar updates, and are applied on top of the current version of their base profile each time you slice. **Delete** removes one; printers then stop offering it.

**Slice options.** **Options** changes the most-used settings on top of the chosen profile for STL and STEP: layer height, walls, top and bottom layers, infill density and pattern, supports (on/off, normal or tree, build plate only), brim type and width, auto-arrange and auto-orient. Empty fields keep the profile's value, which is shown greyed out. **Save preset** stores the current options under a name, shared by all printers (in `settings.json`). 3MF projects keep their own settings, so options don't apply to them.

**Custom profiles.** **Edit profile** saves changed JSON settings under your own name, in `/app/data/slicer-profiles`. A custom profile replaces the chosen profiles for STL and STEP, and the project settings for a 3MF.

**Updates.** At startup and every 24 hours the slicer checks OrcaSlicer's GitHub releases (`api.github.com` and `raw.githubusercontent.com`). **Queue** shows when a newer OrcaSlicer, with its Anycubic profile version, is available. It arrives with a newer slicer image. Set `PROFILE_CHECK_INTERVAL_SECONDS=0` on the slicer to turn the check off.

**Troubleshooting.**
- If the slice controls are missing, check `Slicer__Enabled` and the slicer's logs.
- If the slicer is killed, reduce model complexity or raise its memory limit.
- For a timeout on a multi-plate project, slice one plate at a time.

**Bundled version and source.** The slicer image bundles the official OrcaSlicer 2.5.3 AppImage for its architecture, unpacked unchanged in `/opt/orca`, and the Anycubic profiles from the OrcaSlicer source at the same release ([`v2.5.3`](https://github.com/OrcaSlicer/OrcaSlicer/tree/v2.5.3), commit `40c0512`). OrcaSlicer is licensed under the GNU AGPL v3; the license and a source notice with the exact commit are in `/usr/share/doc/kobra-slicer/` in the image. The build checks each AppImage against the SHA-256 GitHub publishes for it. The MIT-licensed adapter and the [image build files](docker/slicer/) are in this repository.

**Compared to Anycubic Slicer Next.** Earlier versions bundled Anycubic Slicer Next, which only exists for amd64. OrcaSlicer runs on both architectures and has Anycubic profiles for the current Kobra printers. A G-code sliced by the image matches what OrcaSlicer itself produces with the same profiles (the build checks this). Profiles exported from Slicer Next can still be imported when their base profile also exists in OrcaSlicer.

## Home Assistant (MQTT Discovery)

The easiest way: the app publishes the printer and queue to your MQTT broker, and Home Assistant creates the device and entities by itself. No custom component or YAML needed.

1. In Home Assistant, install the **Mosquitto broker** add-on (or use any broker) and the **MQTT** integration. Create a broker user for this app.
2. In the dashboard, open **Advanced → Home Assistant (MQTT)**: tick *Enabled*, fill in the broker host (e.g. `homeassistant.local`), port `1883`, and the username and password. Save. The card shows "Connected to the broker" or the error.
3. A device named after your printer appears under *Settings → Devices & services → MQTT*.

Entities, per printer profile (only the active printer gets live updates):

| Type | Entities |
|---|---|
| Sensors | Status, Progress, Current layer, Total layers, Time remaining, Time elapsed, File, Nozzle temperature/target, Bed temperature/target, Fan speed, Queue waiting, Next in queue |
| Binary sensors | Printer connected, Printing, Queue paused, Plate clear, Plate needs clearing |
| Buttons | Pause print, Resume print, Stop print (same as Stop on the dashboard), Plate is clear |
| Switch | Light |
| Select | Print speed (Silent, Standard, Sport) |
| Image | Print preview (thumbnail of the current or last file, from the printer) |
| ACE (first unit) | Temperature, Humidity, Active slot, Slot 1–4 (material; colour, remaining % and ready as attributes), Slot 1–4 remaining (%), Run-out refill, Drying, Drying temperature/remaining, Drying preset, Start/Stop drying |
| Statistics | Prints, Failed prints, Total print time, Filament used, Filament cost, Filament through nozzle, Abrasive filament through nozzle, Nozzle replaced (button). See [Maintenance tab](#maintenance-tab) |
| Movement | Move X−/X+, Y−/Y+, Move plate up (Z−) / down (Z+) (buttons), Move step (1, 5 or 10 mm, for those buttons), Home X, Y and Z. Same rules as the dashboard: only an idle printer, one move at a time, none during calibration |
| Plate camera | Plate camera (empty, object or unknown; changed %, time and message as attributes), Check plate with camera (button), Plate camera calibration (status; phase, height, pictures and range as attributes), Calibrate plate camera, Stop plate camera calibration. **Calibrate plate camera** is disabled until you enable it in Home Assistant: it moves the plate over its whole height, so the plate and the space above and under it must be empty |

Notes:
- **Availability:** printer entities go *unavailable* when the printer is offline, and everything does when the app stops (MQTT last will).
- **Publishing:** state is published only when something changes, and retained.
- **Statistics** have their own topic (`kobra_lan_monitor/<printer id>/statistics`) and stay available while the printer is offline.
- **Plate is clear:** the button follows the same rules as in the web UI; it's refused while the printer is busy or offline.
- **Start drying** uses the preset for the loaded materials (the most heat-sensitive one wins), or 50 °C for 8 hours when none is known. Slots are numbered 1–4, as on the printer.
- **Broker problems:** a wrong or unreachable broker never blocks the app. It retries with backoff (5 s up to 5 min).

Docker/Helm: `HomeAssistant__Enabled=true`, `HomeAssistant__Host`, `HomeAssistant__Port`, `HomeAssistant__Username`, `HomeAssistant__Password`, `HomeAssistant__UseTls`, `HomeAssistant__DiscoveryPrefix` (default `homeassistant`), `HomeAssistant__BaseTopic` (default `kobra_lan_monitor`). Environment variables win over the settings page. In Helm, put the plain values under `env:` and the password in `extraEnv` from a Secret.

**Camera:** add an *MJPEG IP Camera* with the MJPEG URL `http://<kobra address>:8899/api/stream.mjpg?token=<API token>` (token from the Queue page; see below).

**Example automation:** a notification when the plate has to be cleared for the next job.

```yaml
automation:
  - alias: Kobra – clear the plate
    trigger:
      - platform: state
        entity_id: binary_sensor.printer_1_plate_needs_clearing
        to: "on"
    action:
      - service: notify.mobile_app_my_phone
        data:
          title: Print finished
          message: "Clear the build plate: {{ states('sensor.printer_1_next_in_queue') }} is next."
          data:
            actions:
              - action: KOBRA_PLATE_CLEAR
                title: Plate is clear
  - alias: Kobra – plate cleared from the notification
    trigger:
      - platform: event
        event_type: mobile_app_notification_action
        event_data: { action: KOBRA_PLATE_CLEAR }
    action:
      - service: button.press
        target: { entity_id: button.printer_1_plate_is_clear }
```

(Entity IDs follow your printer's name; `printer_1` is the default name.)

## REST API

For scripts, or Home Assistant without MQTT: generate an API token on the **Queue** page (card "Home Assistant / API"). The token is separate from the slicer key: the slicer key can only upload, this one can control the printer. Every call needs `Authorization: Bearer <token>` (or `X-Api-Key: <token>`).

| Method | Path | What it does |
|---|---|---|
| GET | `/api/v1/status` | Printer and queue status (see below) |
| POST | `/api/v1/print/pause` | Pause the current print |
| POST | `/api/v1/print/resume` | Resume it |
| POST | `/api/v1/print/stop` | Stop the print (same as Stop on the dashboard) |
| POST | `/api/v1/light` | `{"on": true}` |
| POST | `/api/v1/temperature` | `{"nozzle": 210, "bed": 60}`, either or both (nozzle 0–300, bed 0–120) |
| POST | `/api/v1/queue/plate-cleared` | Confirm the plate is empty, so the next queued job starts |
| POST | `/api/v1/queue/pause` / `/resume` | Pause or resume the queue |
| GET | `/api/stream.mjpg?token=<token>` | Camera as MJPEG (query token, because HA's MJPEG camera can't send headers) |

Commands answer `200 {"ok":true}`; `503` means there's no live connection to the printer. `/status` returns flat JSON:

```json
{
  "connected": true, "printer": "Kobra S1 Max", "state": "printing", "printing": true,
  "progress": 42, "layer": 40, "totalLayers": 100, "remainingSeconds": 1210, "elapsedSeconds": 890,
  "fileName": "cube.gcode", "nozzleTemp": 210, "nozzleTarget": 210, "bedTemp": 60, "bedTarget": 60,
  "fanPercent": 100, "lightOn": true,
  "queue": { "waiting": 2, "onHold": 1, "nextJob": "benchy.gcode", "currentJob": "cube.gcode",
             "plateClear": false, "paused": false, "waitingForPlate": false }
}
```

`queue.waitingForPlate` is the "go clear the build plate" signal, which is useful for a notification automation.

Home Assistant `configuration.yaml` (put the token in `secrets.yaml` as `kobra_token: "Bearer <token>"` and `kobra_stream: "http://kobra.local:8899/api/stream.mjpg?token=<token>"`):

```yaml
rest:
  - resource: http://kobra.local:8899/api/v1/status
    headers:
      Authorization: !secret kobra_token
    scan_interval: 10
    sensor:
      - name: Kobra state
        value_template: "{{ value_json.state }}"
      - name: Kobra progress
        value_template: "{{ value_json.progress }}"
        unit_of_measurement: "%"
      - name: Kobra time remaining
        value_template: "{{ value_json.remainingSeconds }}"
        unit_of_measurement: s
        device_class: duration
      - name: Kobra nozzle
        value_template: "{{ value_json.nozzleTemp }}"
        unit_of_measurement: "°C"
        device_class: temperature
      - name: Kobra bed
        value_template: "{{ value_json.bedTemp }}"
        unit_of_measurement: "°C"
        device_class: temperature
      - name: Kobra queue waiting
        value_template: "{{ value_json.queue.waiting }}"
    binary_sensor:
      - name: Kobra printing
        value_template: "{{ value_json.printing }}"
      - name: Kobra plate needs clearing
        value_template: "{{ value_json.queue.waitingForPlate }}"

rest_command:
  kobra_pause:
    url: http://kobra.local:8899/api/v1/print/pause
    method: post
    headers:
      Authorization: !secret kobra_token
  kobra_resume:
    url: http://kobra.local:8899/api/v1/print/resume
    method: post
    headers:
      Authorization: !secret kobra_token
  kobra_plate_cleared:
    url: http://kobra.local:8899/api/v1/queue/plate-cleared
    method: post
    headers:
      Authorization: !secret kobra_token
  kobra_light:
    url: http://kobra.local:8899/api/v1/light
    method: post
    headers:
      Authorization: !secret kobra_token
    content_type: application/json
    payload: '{"on": {{ on | default(true) | tojson }}}'

camera:
  - platform: mjpeg
    name: Kobra camera
    mjpeg_url: !secret kobra_stream
```

## Login options

You choose during setup, and can change it later under **Advanced → Login & security**:

| Mode | What it does |
|---|---|
| `local` (default) | A login form with the username and password from setup. Sessions last 30 days, renewed on use. |
| `basic` | HTTP Basic auth with the same username and password: the browser asks, and `curl -u user:pass` works. There's no logout; close the browser instead. |
| `oidc` | Single sign-on through your identity provider (Authentik, Keycloak, Authelia, Zitadel, Google…), using Authorization Code + PKCE. Optionally only for one group or claim. Logging out also ends the session at the provider. |
| `none` | No login. Only for a trusted network, or behind a reverse proxy that does its own login (Authelia, oauth2-proxy…). Every page shows a warning. |

The slicer key and the Home Assistant API token work the same in every mode. Machine access never goes through the browser login, and `none` doesn't open it up.

**Environment variables** override what's saved in the app, field by field (useful for Docker/Helm and secrets):

| Variable | Example |
|---|---|
| `Auth__Mode` | `local`, `basic`, `oidc`, `none` |
| `Auth__PublicUrl` | `https://kobra.example.com` (external URL behind a reverse proxy; used for the OIDC redirect URI) |
| `Auth__Oidc__Authority` | `https://auth.example.com/application/o/kobra/` |
| `Auth__Oidc__ClientId` / `Auth__Oidc__ClientSecret` | from your provider |
| `Auth__Oidc__Scopes` | `openid profile email groups` (default `openid profile email`) |
| `Auth__Oidc__RequiredClaim` | `groups=kobra`: others get a "no access" page |
| `Auth__Oidc__DisplayName` | `Authentik`, which shows as "Log in with Authentik" |
| `Auth__Oidc__AllowLocalLogin` | `false` hides the username/password form once SSO works |
| `Auth__Oidc__SessionHours` | `12` (default): after this, log in through the provider again |
| `Auth__ForceLocal` | `true`: **recovery** when SSO is broken; forces the local login form |

**Locked out?** If single sign-on is broken and the local form is off, start the app once with `Auth__ForceLocal=true` (or `Auth__Mode=none`), fix the settings, and remove the variable again.

**Setting up the provider.** Register a confidential client with this redirect URI:
`https://<your kobra address>/signin-oidc`. For logout, add the post-logout redirect URI `https://<your kobra address>/signout-callback-oidc`.

- **Authentik:** create an OAuth2/OpenID provider (confidential, the redirect URI above) and an application. The issuer is `https://authentik.example.com/application/o/<application-slug>/`. Group names arrive in the `groups` claim, so `Auth__Oidc__RequiredClaim=groups=kobra` limits access to the `kobra` group.
- **Keycloak:** create an OpenID Connect client with client authentication on, the redirect URI above as *Valid redirect URI*, and `/signout-callback-oidc` as *Valid post logout redirect URI*. The issuer is `https://keycloak.example.com/realms/<realm>`. For groups, add a *Group Membership* mapper (token claim name `groups`, full group path off).

```yaml
# docker-compose.yml
    environment:
      Auth__Mode: oidc
      Auth__PublicUrl: https://kobra.example.com
      Auth__Oidc__Authority: https://keycloak.example.com/realms/home
      Auth__Oidc__ClientId: kobra
      Auth__Oidc__ClientSecret: ${KOBRA_OIDC_SECRET}
      Auth__Oidc__RequiredClaim: groups=kobra
```

```yaml
# Helm values
auth:
  mode: oidc
  publicUrl: https://kobra.example.com
  oidc:
    authority: https://keycloak.example.com/realms/home
    clientId: kobra
    existingSecret: kobra-oidc        # kubectl create secret generic kobra-oidc --from-literal=client-secret=…
    requiredClaim: groups=kobra
```

Behind a reverse proxy, either set `Auth__PublicUrl`, or let the proxy's `X-Forwarded-*` headers through with `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` (only when the app is reachable through the proxy alone).

## Installation

### Docker (Linux, NAS, Raspberry Pi)

You need Docker with the Compose plugin. Download [`docker-compose.yml`](docker-compose.yml) (or clone the repo) and run:

```sh
docker compose up -d
```

This pulls `ghcr.io/gwiersma/kobra-lan-monitor` (linux/amd64 and linux/arm64, so it also runs on a Raspberry Pi). Open `http://<host-ip>:8899` and complete the one-time setup form.

Image tags:
- `latest`: the newest release.
- `1.2.3` / `1.2`: a specific release.
- `edge`: the current `master` branch.
- `develop` / `sha-<commit>`: the `develop` branch, ahead of the next release (linux/amd64 only, no slicer image: use it with the slicer of the last release).

Notes:
- Settings and the print queue live in the `kobra-data` volume (`/app/data`). They survive `docker compose down`/`up` and upgrades. `docker compose down -v` deletes them.
- The image bundles ffmpeg, so the camera stream works out of the box.
- The container runs as a non-root user and has a `/healthz` healthcheck.
- The default bridge network is enough: the app only makes outgoing connections to the printer.
- **Upgrade:** `docker compose pull && docker compose up -d`.
- **Build from a checkout instead:** add `--build`.

Without Compose:

```sh
docker run -d --name kobra-lan-monitor -p 8899:8899 -v kobra-data:/app/data ghcr.io/gwiersma/kobra-lan-monitor:latest
```

#### With the built-in slicer

The [built-in slicer](#built-in-slicer) runs in a second container, `ghcr.io/gwiersma/kobra-lan-monitor-slicer` (linux/amd64 and linux/arm64).

Start both containers with the `slicer` profile:

```sh
docker compose --profile slicer up -d
```

Use the same tag for the app and the slicer image. They are published together. Add `--build` to build both from a checkout. The slicer build downloads the OrcaSlicer AppImage from GitHub and checks its SHA-256. To build another OrcaSlicer release, pass the build arguments `python3 docker/slicer/orca_updates.py` prints.

The published slicer `edge` tag uses the newest OrcaSlicer release. A scheduled CI check rebuilds and republishes it when there is a newer release than the image. Release tags and local builds use the version pinned in the Dockerfile.

The slicer container is hardened: read-only, all capabilities dropped, and a 2 GB tmpfs for `/tmp`. Its port is not published; only the app talks to it. The app also authenticates to it with a token: on first start it writes a random token to the small `slicer-token` volume, and the slicer reads it from there (read-only). Other containers on the same Docker network get `401` from everything but `/healthz`. To set the token yourself, use `Slicer__Token` on the app and `SLICER_TOKEN` on the slicer. These variables (in a `.env` file next to `docker-compose.yml`, or in your shell) tune it:

| Variable | Default | Meaning |
| --- | --- | --- |
| `KOBRA_SLICER_ENABLED` | `auto` | `auto`: slicer on when the app runs on amd64 or arm64. `true`/`false` force it. |
| `KOBRA_SLICER_CPUS` / `KOBRA_SLICER_MEMORY` | `4` / `2g` | CPU and memory limit of the slicer container. |
| `KOBRA_SLICE_TIMEOUT_SECONDS` | `120` | The app's deadline per slice job. |
| `KOBRA_SLICER_MAX_SLICE_TIME` | `120` | Time cap inside the slicer. Raise it together with the timeout above. |
| `KOBRA_SLICER_MAX_TRIANGLES` | `1000000` | Triangle limit per plate. |
| `KOBRA_SLICER_UPDATE_CHECK_SECONDS` | `86400` | How often the slicer checks for a newer OrcaSlicer release; `0` turns it off. |

Check the slicer with `docker compose --profile slicer logs slicer`.

Without Compose, put both containers on one network:

```sh
docker network create kobra
docker run -d --name kobra-slicer --network kobra --read-only --tmpfs /tmp:size=2g --cap-drop ALL \
  ghcr.io/gwiersma/kobra-lan-monitor-slicer:latest
docker run -d --name kobra-lan-monitor --network kobra -p 8899:8899 -v kobra-data:/app/data \
  -e Slicer__Url=http://kobra-slicer:8080 ghcr.io/gwiersma/kobra-lan-monitor:latest
```

### Kubernetes (Helm)

The Helm chart runs the app with a PersistentVolumeClaim for settings and the print queue, a Service, and an optional Ingress. The built-in slicer is included and on by default.

Install from a checkout of this repo. This uses the `edge` images:

```sh
helm install kobra charts/kobra-lan-monitor -n kobra --create-namespace
kubectl -n kobra port-forward svc/kobra-kobra-lan-monitor 8899:8899
```

Then open http://localhost:8899/ and complete the setup form. Every release `vX.Y.Z` also publishes the chart to the OCI registry, using image tag `X.Y.Z`:

```sh
helm install kobra oci://ghcr.io/gwiersma/charts/kobra-lan-monitor --version <X.Y.Z> -n kobra --create-namespace
```

**The slicer on Kubernetes.** The slicer image is multi-arch, so it runs on amd64 and arm64 nodes. Pick the mode that fits your cluster:

| Wanted | Values | Result |
| --- | --- | --- |
| Separate Pod (default) | `slicer.mode=deployment` | The slicer gets its own Deployment; a NetworkPolicy lets only the app reach it. Use `slicer.nodeSelector` to keep slicing off small nodes. |
| One Pod | `--set slicer.mode=sidecar` | The slicer runs inside the app's Pod. |
| No slicer | `--set slicer.enabled=false` | The app hides the slice controls. |

Check it with `kubectl -n kobra get pods -o wide`. In deployment mode the slicer Pod is called `kobra-kobra-lan-monitor-slicer-…`.

**Ingress, persistence, login settings and all other values:** see the [chart README](charts/kobra-lan-monitor/README.md).

**Upgrade:** `helm upgrade kobra charts/kobra-lan-monitor -n kobra`, or the OCI chart with a new `--version`.

**Uninstall:** `helm uninstall kobra -n kobra`. The PVC with your settings is kept on purpose. Delete it with `kubectl -n kobra delete pvc -l app.kubernetes.io/instance=kobra`.

### Development

The ASP.NET Core entry point is `Program.cs`. Application code is grouped by feature under `src/`, the dashboard assets are under `wwwroot/`, and the headless slicer lives under `docker/slicer/`. Deploy with the Docker image or the Helm chart; running from source is for development.

Requirements: the .NET 10 SDK and ffmpeg on the `PATH` (or set `FfmpegPath`).

```sh
dotnet run -- --HttpPort=8899
dotnet test tests/KobraLanMonitor.Tests
```

- Settings go to `KOBRA_LAN_MONITOR_DATA_DIR` (in the container: `/app/data`). Without it, they go to the per-user data folder (`~/.local/share/KobraLanMonitor` on Linux).
- **A second, isolated instance** (for example against a test printer): set `KOBRA_LAN_MONITOR_DATA_DIR` to its own folder and give it another `--HttpPort`.

### Cameras

The printer's onboard camera works out of the box. A generic USB webcam on the printer also works on stock firmware:
- **Microsoft LifeCam HD-3000** (720p) works cleanly.
- **Razer Kiyo** (1080p by default) streams with a "doubled frame" artifact, also in Slicer Next, so it's the printer's video pipeline. A **720p webcam is the safer choice.**

Or skip the printer's camera and add a network (RTSP) camera per printer on the dashboard.

## Maintenance tab

Lifetime statistics per printer, kept in `statistics.json` in the data folder, apart from the queue: removing finished jobs never lowers them.

- **Prints and print time:** every print the monitor sees end counts once, also prints started from the printer screen or a slicer. Failed and cancelled prints count as prints and as *failed*. A restart during a print doesn't count it twice; if the app was down when it ended, it counts as failed.
- **Filament:** grams come from the G-code of queue jobs. A failed or cancelled print counts its share up to where it stopped. Prints from outside the queue count without grams (shown as "without filament data").
- **Cost:** set a price per kg per material type, and one for the rest, under *Filament prices*. Each print is costed at the prices that apply when it ends.
- **Nozzle:** filament through the current nozzle, and the abrasive part of it (types with CF or GF, such as PLA-CF, PAHT-CF or PC-GF). Press **Nozzle replaced** (here or in Home Assistant) after a swap to reset both.
- **ACE spools:** remaining filament per slot, for spools the printer reports an amount for.
- **Starting values:** carry over earlier totals, for example the last Anycubic cloud values from Home Assistant's history.

API: `GET`/`PUT /api/statistics` (starting values), `POST /api/statistics/nozzle-replaced`, `GET`/`PUT /api/settings/filament-prices`. Add `?printerId=` for a printer other than the active one.

## Advanced tab

Settings and occasional-use features, each marked with how sure we are it works (*live-verified*, *wire-confirmed* or *guess*):

- **Settings:** login & security, and [Home Assistant (MQTT)](#home-assistant-mqtt-discovery).
- **Firmware:** the printer's current firmware version. The LAN protocol doesn't report available updates. The public version check needs a firmware manifest that isn't shipped in this fork yet, so it shows an error for now (tracked in #91). The *cloud OTA status* only shows what the printer's own cloud connection last reported, which stays empty in LAN mode.
- **Diagnostics:** live toolhead position and raw status.
- **Time-lapse videos:** browse the printer's time-lapses.
- **Unconfirmed commands:** disable steppers, and ACE **Feed** / **Unwind**. These are real command names from the printer's firmware that send without error, but no physical effect has been confirmed yet. They're kept as leads.
- **Confirmed not possible:** what the stock LAN protocol doesn't offer.

Dates next to some files are deliberately blank: for files tied to a print task the printer sometimes reports a meaningless counter instead of a timestamp.

## Known limitations

- This uses an undocumented protocol. A firmware update can change or break it without warning.
- No raw G-code (homing, arbitrary M/G-codes): the stock LAN protocol doesn't offer it. Only custom firmware such as Rinkhals has that.
- No firmware update notifications: the printer doesn't report available updates over LAN (see #91).
- One printer is connected at a time.
- ACE slot mapping at print start follows community captures and is being verified on a printer.

## Security updates

- **Every pull request and master build** is scanned with [Trivy](https://trivy.dev): the NuGet dependencies, the Dockerfiles and Helm chart, secrets, and both images. Fixable HIGH or CRITICAL vulnerabilities fail the build, and the results appear in the repository's *Security* tab. A vulnerable NuGet package also fails `dotnet build` (NuGet audit).
- **Every day** the published images are scanned again. If `:edge` has a fixable HIGH/CRITICAL finding it is rebuilt from scratch, which pulls in the fixed base image and OS packages (the Dockerfiles upgrade packages at build time). For a release (`:latest`) the scan opens an issue listing what to upgrade; a new patch release fixes it, and the issue closes itself when the scan is clean.
- **Pinning a version?** Follow the releases, or use `edge` to get rebuilt images automatically.

## Origin and credits

This is a fork of [A-to-PC/kobra-lan-monitor](https://github.com/A-to-PC/kobra-lan-monitor), built during Kobra 3 Max ownership. See [Kobra 3 Max: The Long Way Round](https://github.com/A-to-PC/Kobra-3-Max-Journey) for that story. The fork adds the print queue, the built-in slicer, slicer and OrcaSlicer integration, the ACE features, Home Assistant, single sign-on, Docker and Helm.

The protocol work was reverse-engineered independently and cross-checked against:
- [rvanderp3/kobra-connect](https://github.com/rvanderp3/kobra-connect), the most complete public MQTT command reference;
- [SlimQuiggle/KobraCache](https://github.com/SlimQuiggle/KobraCache), which confirmed the file list/delete commands on a Kobra S1;
- Rinkhals, Kobralink and kobracontrol captures, for the ACE slot mapping.

## License

MIT. See [LICENSE](LICENSE).
