# ACE Pro

## What you see

Per ACE unit, on the dashboard's **Filament** card:
- The four slots with **colour and material**, and which slot is feeding. The spool icon shows the **percentage remaining** when the ACE reports it.
- **Temperature and humidity** of the unit, for example *27 °C, 21% humidity*.
- Spools **without RFID** show no remaining percentage instead of a misleading 0%: the printer doesn't know how much is left on them. Fill it in yourself, see below.

## Changing a spool

![Setting the weight, material and colour of a spool](images/spool.png)

Click a spool on the Print page:

- **Material and colour** go to the printer, just like on its own screen. The app waits until the printer reports the change and says so when it doesn't take it over. Not possible during a print.
- **Filament on a full spool:** 1000 g unless you change it, for example 250 g for a sample spool. The grams left are the reported percentage of this weight.
- **Left on it now:** for a spool the printer has no amount for. The app takes off every print from the queue: a finished one in full, a stopped one by its progress. Prints started outside the queue aren't taken off.

The weight belongs to the spool, not to the slot. It goes back to 1000 g when another spool comes in: the slot was empty, another tag was read, or there is suddenly more filament on it. If you swap a spool while the app or the ACE is off, for one that looks the same, check the weight yourself.

**After a restart of the ACE** the printer can forget how much is left on a spool. The app remembers the last percentage the printer gave and goes on from there: it takes off the prints from the queue, until the printer reports an amount again. When two or more slots become empty at the same moment, the app takes that for a restart and keeps what it knew about those spools. With only one spool loaded it can't tell a restart from taking the spool out, and forgets it.

## Drying

Choose what to dry under **Dry for** to fill in the preset, or pick **Custom** to set a temperature from 35 °C up to the unit's limit and a time from 1 to 24 hours. ACE Pro is limited to 55 °C and ACE 2 Pro to 65 °C. If the printer does not identify the model, the app uses 55 °C. When several materials are loaded, the lowest preset temperature is suggested. [ACE Pro manual](https://wiki.anycubic.com/%E5%90%84%E6%9C%BA%E5%9E%8B%E8%AF%B4%E6%98%8E%E4%B9%A6/k3c/anycubic_kobra_3_combo_user_manual-en-v1.7.pdf#page=22) · [ACE 2 Pro specifications](https://store.anycubic.com/products/ace-2-pro)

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

The presets are also available as `GET /api/drying/presets`, and as **Drying preset** / **Start drying** in [Home Assistant](home-assistant.md).

## Mapping filaments to slots

For a queued job, **Slots** chooses which ACE slot feeds each filament of the G-code. The app suggests a mapping from the live ACE status: a loaded slot with the same material first, then the closest colour. It warns when a slot holds another material, is empty or isn't reported, and the mapping is sent along with the print start. See [Print queue](queue.md) for the details.

## Syncing the ACE to your slicer

- **Anycubic Slicer Next** syncs with the printer itself, as usual. The app doesn't change that.
- **OrcaSlicer 2.5+** can read the ACE slots from this app: see [OrcaSlicer: sync the ACE slots](slicers.md#orcaslicer-sync-the-ace-slots).
