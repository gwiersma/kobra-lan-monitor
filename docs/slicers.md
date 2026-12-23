# Printing from your slicer

The app speaks the small part of the OctoPrint API that slicers use for network upload, and (for OrcaSlicer) the part of Moonraker's API that syncs filament. Both use the same **slicer API key**.

**Get a key:** on the **Queue** page, press **Generate API key**. It's shown once and copied to your clipboard; generate a new one if you lose it. The key can only upload and put jobs in line. It can't control the printer, and it works the same in every login mode.

## Which slicer, which route

| Slicer | Upload to the queue | ACE filament sync |
|---|---|---|
| OrcaSlicer 2.5+ | Moonraker (below) or Octo/Klipper | Yes, through Moonraker |
| OrcaSlicer (older), PrusaSlicer, Cura | Octo/Klipper / OctoPrint | No |
| Anycubic Slicer Next | No network upload to this app: export the G-code and add it on the Queue tab | Its own sync with the printer |
| Any (STL/STEP/3MF) | The [built-in slicer](built-in-slicer.md) on the Queue tab | Slot mapping per job |

## OctoPrint upload (OrcaSlicer, PrusaSlicer, Cura)

1. Open the printer's network connection settings and choose host type **Octo/Klipper** (called OctoPrint in some slicers):
   - **OrcaSlicer:** the **Connection** button next to the printer selector (Wi-Fi icon) → Host type `Octo/Klipper`, Hostname `http://<host>:8899` (or your HTTPS address), API Key: your key. Press **Test**.
   - **PrusaSlicer:** Printer settings → Physical printer → Host type `OctoPrint`, same address and key.
   - **Cura:** the OctoPrint Connection plugin, same address and key.
2. After slicing:
   - **Upload and Print**: the job goes straight in line. It prints when it is its turn, the printer is idle and the plate is clear.
   - **Upload**: the job is only sent. On the Queue page it says *Needs your OK*, and it does not print until you press **OK to print** there.

   See [From file to print](queue.md#from-file-to-print) for the whole route.

**Anycubic Slicer Next** can't add an OctoPrint connection: version 2.0.0.7 still contains the code, but the Connection button isn't shown for Anycubic printers. Use **Export G-code / plate sliced file** and add the file on the Queue tab, or upload the model to the built-in slicer.

From a script:

```
curl -H "X-Api-Key: <key>" -F file=@model.gcode -F print=true http://<host>:8899/api/files/local
```

## OrcaSlicer: sync the ACE slots

OrcaSlicer 2.5 and later can read the ACE slots through the monitor's Moonraker-compatible API. Choose the built-in **Moonraker** agent with the steps below, or use the [**Kobracharmer** agent](#orcaslicer-send-calibration-choices-with-the-print) for ACE sync and per-job print options in the same preset.

1. Turn on printer agents: **Preferences → Developer → Use printer agents instead of print hosts**, then restart OrcaSlicer. Without this the **Printer Agent** setting doesn't exist.
2. Switch to **Advanced** mode, open the printer settings (**Basic information → Advanced**) and set **Printer Agent** to `Moonraker`. This is not the *Moonraker (Klipper)* host type in the connection dialog: that one only uploads and doesn't sync filaments.
3. Connect the printer: the app's address (for example `kobra.example.com` on port 443 with HTTPS, or `http://<host>:8899`) and your slicer API key in the API key / password field.
4. On the **Prepare** tab, use the filament **Sync** button. Each ACE slot becomes a filament with its material and colour; a slot that isn't ready comes through empty. Slots are numbered across units: unit 1 is slots 1–4, unit 2 is 5–8.
   - The printer only reports the material (and doesn't pass on NFC/RFID data for most spools), so the brand is a setting on the **Queue** page: **ACE filaments in OrcaSlicer**. With *Anycubic presets* (the default) a PETG slot syncs as *Anycubic PETG*; with *Generic presets* as *Generic PETG*. Materials without an Anycubic preset in OrcaSlicer always sync as Generic.
5. **Send** only sends the job (press **OK to print** on the Queue page); **Print** puts it in line. Both wait for a clear plate.

To check the app side without OrcaSlicer:

```
curl -H "X-Api-Key: <key>" "http://<host>:8899/server/database/item?namespace=lane_data"
```

This should list one lane per ACE slot. The app only answers what OrcaSlicer needs: `/server/info`, `/printer/objects/query`, the `lane_data` namespace, `/server/files/upload` and the print-start command `SDCARD_PRINT_FILE`. Other G-code such as pause or cancel is refused, and there's no websocket, so OrcaSlicer's live status panel stays empty. The setting names above are from OrcaSlicer 2.5.3.

## OrcaSlicer: send calibration choices with the print

The [Kobracharmer printer agent](../integrations/orcaslicer/kobra_lan_monitor.py) is an experimental desktop plugin for queuing jobs with calibration and drying settings. It requires OrcaSlicer 2.5.3 or later and Kobracharmer 1.2.0 or later. The monitor advertises support as `kobra_start_options` in its `/server/info` response.

1. Download the agent from [GitHub Releases](https://github.com/gwiersma/kobracharmer/releases). To try changes ahead of a release, use the [agent file from the repository](../integrations/orcaslicer/kobra_lan_monitor.py). In OrcaSlicer's **Plugins** menu, choose **Install local plugin** and select the file. Enable the plugin and allow its requested access to temporary sliced projects and background threads.
2. Under **Preferences → Developer → Experimental Features**, enable **Use printer agents instead of print hosts**.
3. In the printer preset, set **Basic information → Advanced → Printer Agent** to **Kobracharmer**. Set the print host to the monitor's URL and enter the monitor's **slicer API key**.
4. Allow the plugin to access the monitor's URL. If you set or change the address after enabling the plugin, add the URL under **Plugins → Permissions → Network access**. In the **Device** tab, select the entry marked **(queue)** to connect it.
5. In OrcaSlicer's **Print** dialog, choose **Auto Bed Leveling** and **Flow Dynamics Calibration**. **On** and **Off** apply to this job. **Auto** uses the monitor's printer default. Agent 0.2.5 adds **Auto** to the bed leveling menu and **Resonance compensation** to **Kobracharmer · Print options**, with **Printer default**, **On** and **Off** choices.
6. In **Kobracharmer · Print options**, choose **Before printing** or **During printing** to set a material preset and an optional duration of 1–24 hours. Leave the duration blank to use the preset time. Choose **Add to queue** to save the settings with the job, even while the printer is busy. **Send** uploads a job on hold.

The monitor starts the first queued job automatically when the printer is idle, the queue is running, and the build plate has been confirmed clear. Confirm it with **Plate is clear** on the monitor's **Queue** tab or enable automatic confirmation in the camera plate check. **During printing** requires Kobracharmer 1.2.1 or later, which advertises `kobra_dry_during` in `/server/info`.

The material and time controls require Kobracharmer 1.3.0 and agent 0.2.4 or later. When you select a preset or override the time with **Before printing**, the monitor runs the ACE drying cycle before it sends the print to the printer.

With agent 0.2.5, Orca shows **Build plate issue** when you add a job and the latest camera check for the current queue wait found an object:

> Job queued due to an object on the build plate. Please remove the object, then select “Plate is clear” on the Queue tab in Kobracharmer.

Orca can also notify you if the camera detects an object after the upload, while a job is waiting. That requires agent 0.2.5 and a monitor build that includes `kobra_queue` in the response to `/printer/objects/query?kobra_queue`.

If OrcaSlicer reports **Synchronizing device information timeout** or **Insert storage or free up space before printing**, open the active printer preset and confirm that **Printer Agent** is set to **Kobracharmer**. Installing the plugin only adds it to the list of agents. OrcaSlicer's built-in **Moonraker** agent still tries to synchronize over a WebSocket. If the same monitor address is already saved under another agent in OrcaSlicer, remove that device entry in OrcaSlicer, then select the saved preset again.

In **Prepare**, use the filament **Sync** button to read the ACE slots, materials and colours through the **Kobracharmer** agent. The **Print** dialog also requests the slot information for filament mapping. The agent sends only the selected plate of a sliced 3MF and keeps the original G-code. For the agent interface and permissions, see the [OrcaSlicer Printer Agent documentation](https://github.com/orcaslicer/orcaslicer/wiki/printer_agent).
