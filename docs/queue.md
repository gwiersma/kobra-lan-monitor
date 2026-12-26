# Print queue

The **Queue** page holds a list of print jobs per printer, like OctoPrint's queue. Jobs come from your browser (phone included), from your slicer, or from the built-in slicer. The app stores the G-code itself and only uploads a job to the printer when it's that job's turn.

## From file to print

A job goes through up to three steps. The first one depends on how you sent it:

| How the job got here | Needs your OK first? |
|---|---|
| **Add G-code to queue** in the browser | No, it goes straight in line |
| Slicer, **Upload and Print** (in OrcaSlicer with the Moonraker agent: **Print**) | No, it goes straight in line |
| Slicer, **Upload** (with the agent: **Send**) | Yes |
| The built-in slicer | Yes, so you can look at the result first |

1. **Your OK.** A job that says *Needs your OK* never prints by itself. Press **OK to print** to put it in line, at the place where it stands in the list. The reason: with **Upload** you ask a slicer to send a file, not to print it.
2. **Its turn.** Jobs in line print from top to bottom. The number in front of a job is its place.
3. **An empty plate.** The next job starts once the printer is idle and the plate is confirmed clear: by you, or by the plate camera.

So **OK to print** does not start the printer right away, unless the job is first in line, the printer is idle and the plate is already confirmed clear.

**Do you want to skip the first step?** Choose **Upload and Print** in your slicer.

### Which button does what

| Button | What it does | What it does not do |
|---|---|---|
| **OK to print** | Puts this job in line | Skip the jobs before it, or the plate check |
| **Plate is clear** | Says the plate is empty, so the next job can start | Start a job that still needs your OK |
| **Pause after this print** / **Pause new prints** | Nothing new starts | Stop the print that is running |
| **Continue queue** | Lets the queue go on after a pause | Confirm the plate |
| **Clear queue** | Removes every job that has not started, after a question | Stop the print that is running |

To stop a running print, use **Stop** on the Print page.

## The plate rule

**By default, a print never starts until you confirm the build plate is clear.** The [plate camera](#camera-check-of-the-plate) can take over that confirmation once you have calibrated and tested it. Without it, after every print, and after the app restarts, the queue waits until you press **Plate is clear** (on the Queue page, the dashboard banner, in Home Assistant or through the API). Only then does the next job upload and start. A print you start outside the queue (file browser, Slicer Next) counts too: the queue waits until it's done and you've confirmed the plate.

The printer's state names aren't documented. The queue only starts a job from a state it knows means "idle", and logs any state it doesn't recognise instead of guessing.

## Camera check of the plate

The camera warns about objects on the plate, and can confirm an empty plate for you. Set it up once under **Settings → Plate camera** (the plate card on the Queue page links there):

1. **Calibrate** the camera: a picture of the empty plate at every millimetre of its height (see below).
2. **Draw the detection area** around the plate. The camera also sees the print head and the sides of the printer, and only changes inside the area count. Pick one of the calibration pictures with the slider and tap around the plate; you draw it once. The plate sits lower and smaller in the picture the further it goes down, so when you save, the app follows the plate through the calibration pictures and moves the area along with it to every height (a few seconds). Slide through the heights to check it. Where the plate could not be matched (for instance right under the camera), that height uses the area of the height next to it. **Whole picture** removes the area.
3. Turn the check on. Optionally set the **sensitivity** (1–10; raise it for faint parts, lower it if light changes cause false alarms) and **continue automatically** on an empty plate. That is off by default: a thin or transparent part can look like an empty plate, so only turn it on once the check has been right for a while. While a job is waiting the camera then looks every minute, and the next print starts after two empty pictures in a row. So you only take the print off. First test it with the build plate removed: press **Check again** and make sure the camera does not call that empty, or a print could start without a plate.

After every print, once the printer is idle, the app reads the plate height (Z) from the printer, takes a camera picture and compares it with the one calibration picture nearest that height (within 2 mm), inside the area where the plate is at that height. The comparison allows the whole picture to be up to about 2 pixels off, because a plate a fraction of a millimetre higher or lower looks slightly shifted.

- Next to **Plate is clear** on the Queue page you see the picture and the result: *The camera sees an empty plate*, *The camera still sees something on the plate*, or *could not check*. **Check again** takes a new picture.
- If the camera sees an object while a job is waiting, the Queue page shows **Build plate issue**. Remove the object, then select **Plate is clear**. The app asks for confirmation if the camera's latest picture still shows an object.
- Confirming the plate clear also refreshes the picture at that height.
- Without a calibration the check only works at heights where you confirmed the plate clear before; elsewhere it says so instead of reporting an object.

The check analyses a 640 × 480 greyscale image to retain detail from thin objects, from the live-view camera with its rotation settings. The printer's own camera is switched off after the check unless someone is watching it.

### Calibration

**Calibrate camera…** takes a picture of the empty plate at every millimetre of its travel, so every check finds a picture at its height (at most 0.5 mm away). The printer moves the plate up to 2 mm below the nozzle, then down to its lowest point and back to where it was. **Before you start, make sure the plate is empty and nothing is above or under it**: anything in the way can damage the build plate or the printer. The dialog asks you to confirm that.

- **Printer sizes:** the calibration has no fixed height. It runs until the printer can go no further, up to 600 pictures (600 mm). It takes about half an hour on a Kobra S1 Max (350 mm); a smaller printer is done sooner, a taller one later.
- **Printer types:** it is made for printers whose plate moves up and down (Kobra S1 and S1 Max) and only tested on the S1 Max. On printers whose plate moves back and forth (Kobra 3 series, Kobra X) it is not tested. There the print head moves up instead, and the plate may stand somewhere else after a print than during the calibration, so the check can be unreliable. Leave **continue automatically** off on those.
- The Print page shows **Printer busy: calibrating the build plate detection** with the progress and a stop button. The queue starts no print and manual moves are refused meanwhile. **Stop calibration** stops it at any time; the plate then stays where it is.
- Every move is checked against the height the printer reports. Anything unexpected (no answer, a move of the wrong size) stops the calibration. The pictures from an earlier calibration are kept until a new one finishes.
- A finished calibration removes the detection area, because the camera may have moved. Draw it again on one of the new pictures.
- Calibrate again after moving the camera.

## Managing jobs

- **Add:** **Add G-code to queue** takes `.gcode` and `.gcode.3mf` files (one job per plate).
- **Order:** move waiting jobs up or down with the arrows.
- **Copies:** print a job several times with − / +. Every copy needs its own **Plate is clear**.
- **Start options** cover auto-leveling, resonance compensation, flow calibration, and ACE drying before or during printing. A job's **On** or **Off** choice overrides the monitor's printer defaults. If a job inherits a setting whose default is **Not sent**, the monitor omits that option from the start command and the printer decides. During-print drying starts once the printer reports that the job is printing. It uses the chosen material preset and duration, or selects them from the loaded ACE materials and preset times.
- **When something goes wrong:** if a print fails or is cancelled, or the upload or start fails, the job is marked failed and **the queue pauses**. Nothing else starts until you press **Continue queue**. **Retry** puts the failed job back at the front and keeps the copies that already printed.
- **The printer still has an old print task:** after a print is stopped, the printer can keep that task without showing it, and then refuses every new print (code 10101). The app warns when it sees such a task. If the printer refuses a job, the job stays in line and the queue pauses. Turn the printer off and on, press **Continue queue**, and confirm the plate. The log has the code and message of every print report (`Print report: ...`).
- **History:** failed jobs are shown by default; **Show completed prints** adds the successful ones with their time and duration. **Print again** queues one again. Deleting a job from history also deletes its stored G-code.
- **Storage:** the History part shows how much space the stored G-code takes and how much is free on the disk of the app. **Clean up** deletes finished prints by age, with their G-code. Files on the printer are separate: clean those up on the **Files** page.

## ACE slots per job

**Slots** chooses which ACE slot feeds each filament of a job:
- The app suggests a slot from the live ACE status: a loaded slot with the same material first, then the closest colour.
- It warns when a slot holds another material, is empty, or isn't reported.
- Multi-colour G-code without a saved choice uses the suggestion. Single-colour G-code starts without a mapping, unless you save one.
- A start is refused, and the job marked failed, when a mapped slot is empty or missing, because the printer would refuse it too.
- The mapping is sent with the print start (`ams_settings`). The message format comes from community captures (Rinkhals, Kobralink, kobracontrol). A spool holder next to an ACE (Kobra X) isn't supported.

## Enough filament?

A job that needs more filament than its spool holds doesn't start. The Print page says how much is left and how much the print needs. Put in a fuller spool and the job goes on by itself, or press **Start anyway**. This counts for one copy.

- The app looks at the slots chosen for the job, the suggested slots of a multi-colour print, or the loaded slot for a single-colour print.
- What is left is an estimate: the percentage the ACE reports of the [spool weight](ace.md#changing-a-spool), or what you filled in. A spool without either is never held back.
- With the ACE's run-out refill on, other spools of the same material and colour count too.
- Home Assistant shows it as **Not enough filament**.
