# Upkeep

The **Upkeep** page shows lifetime statistics per printer, kept in `statistics.json` in the data folder, apart from the queue: removing finished jobs never lowers them.

- **Prints and print time:** every print the monitor sees end counts once, also prints started from the printer screen or a slicer. Failed and cancelled prints count as prints and as *failed*. A restart during a print doesn't count it twice; if the app was down when it ended, it counts as failed.
- **Filament:** grams come from the G-code of queue jobs. A failed or cancelled print counts its share up to where it stopped. Prints from outside the queue count without grams (shown as "without filament data").
- **Cost:** set a price per kg per material type, and one for the rest, under *Filament prices*. Each print is costed at the prices that apply when it ends.
- **Nozzle:** filament through the current nozzle, and the abrasive part of it (types with CF or GF, such as PLA-CF, PAHT-CF or PC-GF). Press **Nozzle replaced** (here or in Home Assistant) after a swap to reset both.
- **ACE spools:** remaining filament per slot, for spools the printer reports an amount for, with an estimate in grams for a 1 kg spool.
- **Starting values:** carry over earlier totals, for example the last Anycubic cloud values from Home Assistant's history.
- **Calibrate the printer:** bed leveling, resonance compensation, heater control and motor noise. Shows only when the printer says it can do this over the network. A Kobra S1 Max (firmware 2.7.2.6) can't: use its own screen.

API: `GET`/`PUT /api/statistics` (starting values), `POST /api/statistics/nozzle-replaced`, `GET`/`PUT /api/settings/filament-prices`. Add `?printerId=` for a printer other than the active one.
