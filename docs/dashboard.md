# Dashboard

The menu on the left (at the bottom on a phone) leads to **Print**, **Queue**, **Files**, **Upkeep** and **Settings**. **Print** is the home page and shows everything about the active printer:

- **Status:** state, progress, layer, time elapsed and remaining, and the file. A progress bar shows how far it is and turns orange while the print is paused.
- **Drying:** an ACE that is drying shows at the top of the side column, with the time left, when it is ready and a stop button.
- **Pause and Stop:** **Pause** turns into **Resume** while paused (it shows *Pausing…* / *Resuming…* in between), and **Stop** ends the print after a confirmation.
- **Loading filament:** click a spool, then *Load into the nozzle* or *Unload from the nozzle*. For an idle printer only; the ACE card shows how far it is, and it can only be stopped on the printer’s own screen. The first ACE Pro only unloads from the printer’s own screen.
- **Skip objects:** leaves out parts of a running print, for example one that came loose. Point at them on the map of the bed or choose them from the list. The button shows for prints from the queue with several objects, sliced with object labels (*Exclude objects* in OrcaSlicer). Skipping cannot be undone.
- **Camera:** a live MJPEG stream with its own Start/Stop. You can use a separate network (RTSP) camera per printer instead of the onboard one, and rotate the picture by 90/180/270°. The onboard video sometimes drops when several apps have the camera open, which a separate camera avoids.
- **Controls:** light on/off, nozzle and bed temperature, the fans (part, side and chamber, as far as the printer has them) and print speed mode (Silent, Standard, Sport), also mid-print. Everything here shows *Set.* once the printer confirms it, and says so when it does not; the speed can only be changed during a print. The light can't be dimmed; the printer only supports on/off. Open *Move the nozzle and plate* to move them while the printer is idle.
- **ACE climate:** humidity and temperature inside the ACE, with what they mean: up to 25% is dry, up to 40% is fine for most filament, above that the page says it is *Time to dry*. **Climate history** opens charts of the last 24 hours, 3 days or 7 days, with the drying times marked. The app stores one reading every five minutes and keeps a week.

  ![Humidity and temperature in the ACE over a day](images/climate.png)

- **Filament:** what each ACE slot holds and how much is left, with an estimate in grams for a 1 kg spool. The printer only reports this for spools with an Anycubic RFID tag. See [ACE Pro](ace.md).
- **Up next:** the first jobs in the [queue](queue.md).
- **Queue banner:** when the queue waits for the plate, a **Plate is clear** button appears on the dashboard too.
- **Several ACE units:** the card shows one at a time, first the one that feeds the printer. Swipe, or use the dots below it; an orange dot means that ACE is drying or too humid.
- **Multiple printers:** switch, rename and remove printers from the menu. **Add a printer** opens the setup guide, which tests the connection and then takes you through the camera and the plate check. One printer is connected at a time; switching reconnects.
- **Theme:** Automatic (follows your device), Light or Dark. Choose a colour scheme under **Settings → Appearance**.

## Files

The **Files** page shows the printer's own storage and USB: browse folders, sort, upload by choosing or dropping a file (it uploads right away), and select a file to see its preview, print it or delete it. **Print** first asks for the [start options](queue.md): auto-leveling, resonance compensation, flow calibration and filament drying. A file on USB can only be started on the printer's own screen: how the printer wants that over the network isn't documented. A file that was printed from the queue also has a 3D view; the printer does not hand its files back, so other files only show their preview picture. The page shows how much space the files take; the printer does not report how much is free. **Clean up** deletes many files at once: pick an age, check the list and confirm. The file of the current print is never selected.
