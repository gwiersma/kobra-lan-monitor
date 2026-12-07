# Kobra LAN Monitor

A self-hosted web dashboard for the Anycubic Kobra 3 (and likely other Kobra 3-generation printers), built by fully reverse-engineering Anycubic's local LAN protocol — no cloud account, no Anycubic app, no third-party relay. It talks directly to your printer over your own network.

Part of a small family of tools built out of real Kobra 3 Max ownership — see [Kobra 3 Max: The Long Way Round](https://github.com/A-to-PC/Kobra-3-Max-Journey) for the full story of why this exists.

Live status, camera streaming, print control, ACE (multi-material) filament and drying control, and remote file/print management, all from a browser on any device on your LAN.

![Kobra LAN Monitor dashboard, live mid-print](docs/dashboard-screenshot.png)

## Features

**Every feature is now live-verified against a real printer — nothing left untested:**
- Live status: state, progress, layer, ETA, nozzle/bed temps, fan, filament slots
- Genuine continuous camera stream (MJPEG, low latency — no polling), with its own Start/Stop control — fully independent of Slicer Next. Optionally point it at a separate network (RTSP/IP) camera per printer instead of the printer's own onboard one — the onboard video pipeline has been observed dropping when more than one app has its camera panel open at once, so a dedicated camera sidesteps that entirely. Only shown once one's actually configured; otherwise the onboard camera works exactly as it always has.
- Pause / Resume / Stop
- File browser (local storage + USB): list, folder navigation, delete, preview thumbnails, upload from your PC, and start a print from any file
- ACE units: filament colours, material types, active slots and adjustable drying settings per detected unit
- Controls card — light on/off, nozzle/bed temperature, fan speed, print-speed-mode adjustment mid-print (each confirmed live: a commanded value shows up as the real target temp/speed on the printer itself, not just in the UI). Light brightness isn't included — confirmed via Slicer Next's own UI that this light hardware isn't dimmable, on/off is all it supports.
- Auto/Light/Dark theme, shared across both tabs — follows your OS by default, or pick one explicitly via the toggle in the nav bar
- Multiple printers — add, rename, and switch between as many Anycubic printers as you own from the nav bar. Only one is ever actively connected/monitored at a time; switching is a deliberate reconnect, not several MQTT sessions running at once

## Print queue

A third tab, **Queue**, holds a list of G-code jobs per printer, similar to OctoPrint's queue. Add `.gcode` files from your browser (phone included). The app stores them in its own data folder and uploads each one to the printer only when it's that job's turn.

**A print never starts until you confirm the build plate is clear.** After every print, and after the app restarts, the queue waits until you press **Plate is clear**. Only then does the next job upload and start. A print you start from outside the queue (file browser, slicer) also counts: the queue waits until that print is done and you've confirmed the plate.

The printer's state strings aren't documented. The queue only starts a job from a state it knows means "idle", and logs any state it doesn't recognise instead of guessing.

Managing the queue:
- **Order:** move waiting jobs up or down with the arrow buttons.
- **Copies:** print a job several times with − / +. Every copy needs its own **Plate is clear** confirmation.
- **Camera check of the plate:** when you confirm the plate is clear, the app takes a camera picture of the empty plate. After the next print it takes another one and compares the two. The picture and the result ("empty plate" or "still sees something") show next to **Plate is clear**, and confirming while the camera still sees something asks a second time. It only advises: under **Camera check…** you can set the plate area in the picture and the sensitivity, take a new picture of the empty plate, or let an empty plate confirm itself (off by default; a thin or transparent part can look empty). It uses whichever camera the live view uses and switches the printer's own camera off again afterwards unless someone is watching it.
- **When something goes wrong:** if a print fails or is cancelled (or the upload/start fails), the job is marked failed and **the queue pauses**. Nothing else starts until you press **Resume queue**. **Retry** puts the failed job back at the front and keeps the copies that already printed.
- **History:** failed jobs are visible by default. Enable **Show completed prints** to see successful jobs with their time and duration. **Print again** queues a job from history again. Deleting it from history also deletes its stored G-code.
- **Pause:** you can pause the queue yourself at any time.
- **ACE slots:** **Slots** chooses which ACE slot feeds each filament of a job. The app suggests one from the printer's live ACE status: a loaded slot with the same material, then the nearest colour. It warns when a slot holds a different material, is empty or isn't reported. The queue sends the mapping with the print start (`ams_settings`).
  - Multi-colour G-code without a saved choice uses the suggestion.
  - Single-colour G-code starts as before, without a mapping, unless you save one.
  - A start is refused, with the job marked failed, when a mapped slot is empty or missing, because the printer would refuse it too.
  - The message format comes from community captures (Rinkhals, Kobralink, kobracontrol) and isn't yet confirmed on a printer of our own. A spool holder next to an ACE (Kobra X) isn't supported.

### Printing from your slicer

The app speaks the small part of the OctoPrint API that slicers use for network upload, so you can send G-code straight from the slicer into the queue.

1. Open the **Queue** tab and press **Generate API key**. The key is shown once (and copied to your clipboard). Generate a new one if you lose it.
2. In the slicer, open the printer's network connection settings and choose host type **Octo/Klipper** (called OctoPrint in some slicers):
   - **OrcaSlicer:** the **Connection** button next to the printer selector (Wi-Fi icon) → Host type `Octo/Klipper`, Hostname `http://<host-ip>:8899` (or your HTTPS address), API Key: the key from step 1. Press **Test**.
   - **PrusaSlicer:** Printer settings → Physical printer → Host type `OctoPrint`, same address and key.
   - **Cura:** the OctoPrint Connection plugin, using the same address and key.
   - **Anycubic Slicer Next** has no way to add an OctoPrint connection: version 2.0.0.7 still contains the code, but the Connection button isn't there for Anycubic printers. Use **Export G-code / plate sliced file** instead and drop the file into the **Queue** tab, or upload the model to the [built-in slicer](#built-in-slicer).
3. After slicing:
   - **Upload** puts the job in the queue **on hold**. It never starts by itself; tap **Release** in the Queue tab when you want it in line.
   - **Upload and Print** puts it in line straight away. It still only starts once the printer is idle and you've confirmed the plate is clear.

The endpoint accepts `.gcode` and `.gcode.3mf`. To upload from a script, use the same API key.

```
curl -H "X-Api-Key: <key>" -F file=@model.gcode -F print=true http://<host-ip>:8899/api/files/local
```

The API key only works for the slicer endpoints (`/api/version`, `/api/files/local` and the Moonraker subset below). It can upload and put a job in line, nothing else.

#### OrcaSlicer: sync the ACE slots

OrcaSlicer 2.5 and later can also connect as a **Moonraker** printer. Then it reads the ACE slots (material and colour) from the app, the same way Slicer Next syncs them, and uploads to the queue.

1. In OrcaSlicer, switch to Advanced mode, open the printer settings and set **Printer Agent** to `Moonraker`.
2. Connect the printer with the app's address (e.g. `kobra.example.com`, port 443 with SSL, or the IP with port 8899) and the API key from the Queue tab as the password/API key.
3. Use OrcaSlicer's filament **Sync** to fill its slots from the ACE.
4. **Send** puts the job on hold in the queue; **Print** puts it in line. Both wait for a clear plate as usual.

The app answers only what OrcaSlicer needs for this: `/server/info`, `/printer/objects/query`, the `lane_data` database namespace (one lane per ACE slot, tool number = unit × 4 + slot), `/server/files/upload` and the print-start command (`SDCARD_PRINT_FILE`). Other G-code, such as pause or cancel, is refused. There is no websocket, so OrcaSlicer's live status panel stays empty.

**Clear queue** (next to *Pause queue*) removes every waiting job of the active printer in one go, including jobs on hold, after a confirmation. A print that is already uploading or running continues, and history and other printers stay untouched.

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
| Buttons | Pause print, Resume print, Stop print (same as EMERGENCY STOP), Plate is clear |
| Switch | Light |
| Select | Print speed (Silent, Standard, Sport) |
| ACE (first unit) | Temperature, Humidity, Active slot, Slot 1–4 (material; colour, remaining % and ready as attributes), Run-out refill, Drying, Drying temperature/remaining, Drying preset, Start/Stop drying |

Notes:
- **Availability:** printer entities go *unavailable* when the printer is offline, and everything does when the app stops (MQTT last will).
- **Publishing:** state is published only when something changes, and retained.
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

## Home Assistant / REST API

If you'd rather not use MQTT, or for scripts: generate an API token on the **Queue** page (card "Home Assistant / API"). The token is separate from the slicer key: the slicer key can only upload, this one can control the printer. Every call needs `Authorization: Bearer <token>` (or `X-Api-Key: <token>`).

| Method | Path | What it does |
|---|---|---|
| GET | `/api/v1/status` | Printer and queue status (see below) |
| POST | `/api/v1/print/pause` | Pause the current print |
| POST | `/api/v1/print/resume` | Resume it |
| POST | `/api/v1/print/stop` | Stop the print (same as EMERGENCY STOP: the printer needs a reset afterwards) |
| POST | `/api/v1/light` | `{"on": true}` |
| POST | `/api/v1/temperature` | `{"nozzle": 210, "bed": 60}`, either or both (nozzle 0–300, bed 0–120) |
| POST | `/api/v1/queue/plate-cleared` | Confirm the plate is empty, so the next queued job starts |
| POST | `/api/v1/queue/pause` / `/resume` | Pause or resume the queue |
| GET | `/api/stream.mjpg?token=<token>` | Camera as MJPEG (query token, because HA's MJPEG camera can't send headers) |

Commands answer `200 {"ok":true}`; `503` means there's no live connection to the printer. `/status` returns flat JSON:

```json
{
  "connected": true, "printer": "Kobra 3 Max", "state": "printing", "printing": true,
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

## Advanced tab

A second tab (next to Home) for secondary/occasional-use features the main dashboard deliberately stays clear of, split honestly into two sections rather than presenting everything as equally trustworthy:

- **Confirmed Working** — firmware update checking, live toolhead position, and time-lapse video browsing. Live-verified against real hardware, not just found in the firmware.
- **Unconfirmed — kept as breadcrumbs** — disabling steppers and ACE Pro filament feed/unwind. These are real commands (found as literal strings in the printer's own firmware, not guessed, aside from `unwindFilament` which is a best-effort guess) that send cleanly with no error, but real testing found no confirmed physical effect on the printer yet — the exact payload or precondition they need hasn't been found. Kept in the UI rather than deleted, since a real command name is still a real lead for whoever finds the rest.

Every feature carries its actual confidence badge (live-verified / wire-confirmed / guess), explained in a legend at the top of the page.

Firmware updates are two genuinely different checks, kept side by side:
- **K3M version check** — live-verified, works with no cloud account at all. Compares your printer's own reported version against a public, checksummed firmware mirror ([jbatonnet/Rinkhals.Firmwares](https://github.com/jbatonnet/Rinkhals.Firmwares)) and links straight to the matching download plus a USB-install how-to.
- **Cloud OTA status** — passive-only by design, and the one place in this app that still depends on the printer's own cloud connection (off in LAN mode, this app's whole reason to exist). There's no command that can force a check; it only shows whatever the printer's own cloud connection last reported in passing — currently the sole source for the ACE Pro's own firmware version, since that isn't in any LAN report.

If a date shows up blank next to a file, that's deliberate — the printer sometimes reports a bogus tiny counter instead of a real timestamp for files tied to a print task, and the UI hides it rather than show something wrong.

## Installation (Windows)

Grab the installer from the [latest release](https://github.com/A-to-PC/kobra-lan-monitor/releases/latest) — a self-contained one-click `.exe`, bundled ffmpeg included, no .NET SDK required. It adds a Windows Firewall exception automatically (needs one UAC prompt for that) and creates three Start Menu/Desktop shortcuts: **Start**, **Stop**, and **Open** (reopens the dashboard in your browser without restarting anything). First run walks you through the one-time setup form described in step 5 below.

Prefer to build from source instead (or need it on another OS)? See **Setup (build from source)** below.

## Why this exists

Anycubic's own apps (Slicer Next, the Anycubic Cloud app) require a cloud account and don't expose everything the printer's own LAN protocol actually supports. This project talks to the printer the same way those official apps do — a local HTTP handshake to discover per-session MQTT credentials, then mutual-TLS MQTT directly to the printer — just without the cloud account requirement.

Credentials are never hardcoded. Every session performs its own live handshake against your printer's IP to obtain fresh, printer-specific credentials. Nothing here embeds Anycubic's shared fleet secrets.

## Requirements

Using the installer above? Only the last two items apply — it bundles its own runtime and ffmpeg. Building from source needs all four:

- .NET 10 SDK
- `ffmpeg.exe` (Windows build) placed in the project root — not bundled in this repo (keeps the repo small; this is a third-party binary). Grab a static Windows build from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) and drop `ffmpeg.exe` next to `KobraLanMonitor.csproj`.
- Your printer must be on the same LAN, with LAN mode reachable (this is the same connection Slicer Next itself uses).
- A camera — a generic USB webcam works fine on stock firmware, no hacking required, despite what Anycubic's documentation implies about needing their own module.
  - Confirmed working cleanly: **Microsoft LifeCam HD-3000** (720p).
  - Confirmed detected and streaming, but with a "doubled frame" artifact (part of the image is a stale previous frame): **Razer Kiyo** (defaults to 1080p). Reproduced identically in Anycubic's own Slicer Next, so it's the printer's own onboard video pipeline, not something this app or its client can fix.
  - Working theory (two data points, not proven): Anycubic's own official camera accessory is 720p, matching the HD-3000 that works cleanly — the printer's video pipeline may simply be tuned for that resolution and mishandle higher ones like the Kiyo's default 1080p. **A 720p USB webcam is the safer bet** until this gets more data points.

## Setup (build from source)

**1. Get the code onto a permanent location** — this isn't something to run from a Downloads or temp folder, since it's meant to keep running long-term in the background.

- With git: `git clone https://github.com/A-to-PC/kobra-lan-monitor.git C:\Apps\KobraLanMonitor`
- Without git: on this page, click **Code → Download ZIP**, then extract it to a permanent folder, e.g. `C:\Apps\KobraLanMonitor`

**2. Add ffmpeg.** Download a static Windows build from [gyan.dev](https://www.gyan.dev/ffmpeg/builds/) (the "release essentials" zip is fine), and copy `ffmpeg.exe` out of its `bin` folder into the project folder from step 1 — the same folder that has `KobraLanMonitor.csproj` in it.

**3. Build a runnable copy.** From that same folder:

```
dotnet publish -c Release -o publish
```

This creates a `publish` subfolder — that's the actual app. You can ignore the source files after this; `publish` is what you'll run and leave in place.

**4. Run it:**

```
cd publish
dotnet KobraLanMonitor.dll
```

Leave that window open (or run it via Task Scheduler / a Windows service if you want it to survive reboots — not covered here yet). Add `--HttpPort=XXXX` if you want something other than the default `8899`.

**5. Open `http://localhost:8899`** (or `http://<your-pc-ip>:8899` from another device on the same network), and complete the one-time setup form: your printer's LAN IP address, and a username/password for the dashboard itself (this is separate from anything Anycubic-related — it's just to keep your own dashboard private on your network). This only sets up your first printer — if you own more than one, add and switch between them any time via the nav bar.

Settings are stored under `%LOCALAPPDATA%\KobraLanMonitor\settings.json` — outside the project/publish folder entirely, so rebuilding with `dotnet publish` (even into the same `publish` folder) never touches them.

**Running a second, isolated instance** (e.g. to test against a different/emulated printer without touching your real one's config): set the `KOBRA_LAN_MONITOR_DATA_DIR` environment variable before launching that instance to point it at its own settings folder instead of the shared default, and give it a different `--HttpPort`. Two instances never share state unless you point them at the same folder on purpose.

## Running with Docker (Linux, NAS, Raspberry Pi)

You need Docker with the Compose plugin. Download [`docker-compose.yml`](docker-compose.yml) (or clone the repo) and run:

```sh
docker compose up -d
```

This pulls `ghcr.io/gwiersma/kobra-lan-monitor` (linux/amd64 and linux/arm64, so it also runs on a Raspberry Pi). Open `http://<host-ip>:8899` and complete the one-time setup form.

Image tags:
- `latest`: the newest release.
- `1.2.3` / `1.2`: a specific release.
- `edge`: the current `master` branch.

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

### With the built-in slicer (amd64 only)

The [built-in slicer](#built-in-slicer) runs in a second container, `ghcr.io/gwiersma/kobra-lan-monitor-slicer`. Anycubic only publishes Slicer Next for amd64, so this needs an amd64 host. On a Raspberry Pi, skip this: the app hides the slicer and everything else works.

Start both containers with the `slicer` profile:

```sh
docker compose --profile slicer up -d
```

Use the same tag for the app and the slicer image. They are published together. Add `--build` to build both from a checkout. The slicer build downloads Slicer Next from Anycubic's APT repository and checks its SHA-256. Set `ANYCUBIC_SLICER_VERSION` to build another Slicer Next version.

The published slicer `edge` tag uses the newest package from Anycubic's APT index. A weekly CI check rebuilds and republishes it when the index contains a newer version than the image. Release tags and local builds use the version pinned in the Dockerfile by default.

The slicer container is hardened: read-only, all capabilities dropped, and a 2 GB tmpfs for `/tmp`. Its port is not published; only the app talks to it. The app also authenticates to it with a token: on first start it writes a random token to the small `slicer-token` volume, and the slicer reads it from there (read-only). Other containers on the same Docker network get `401` from everything but `/healthz`. To set the token yourself, use `Slicer__Token` on the app and `SLICER_TOKEN` on the slicer. These variables (in a `.env` file next to `docker-compose.yml`, or in your shell) tune it:

| Variable | Default | Meaning |
| --- | --- | --- |
| `KOBRA_SLICER_ENABLED` | `auto` | `auto`: slicer on when the app runs on amd64. `true`/`false` force it. |
| `KOBRA_SLICER_CPUS` / `KOBRA_SLICER_MEMORY` | `4` / `2g` | CPU and memory limit of the slicer container. |
| `KOBRA_SLICE_TIMEOUT_SECONDS` | `120` | The app's deadline per slice job. |
| `KOBRA_SLICER_MAX_SLICE_TIME` | `120` | Time cap inside the slicer. Raise it together with the timeout above. |
| `KOBRA_SLICER_MAX_TRIANGLES` | `1000000` | Triangle limit per plate. |

Check the slicer with `docker compose --profile slicer logs slicer`.

Without Compose, put both containers on one network:

```sh
docker network create kobra
docker run -d --name kobra-slicer --network kobra --read-only --tmpfs /tmp:size=2g --cap-drop ALL \
  ghcr.io/gwiersma/kobra-lan-monitor-slicer:latest
docker run -d --name kobra-lan-monitor --network kobra -p 8899:8899 -v kobra-data:/app/data \
  -e Slicer__Url=http://kobra-slicer:8080 ghcr.io/gwiersma/kobra-lan-monitor:latest
```

## Running on Kubernetes (Helm)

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

**The slicer on Kubernetes.** Anycubic only publishes Slicer Next for amd64, so the slicer always runs on an amd64 node. Pick the mode that fits your cluster:

| Cluster | Values | Result |
| --- | --- | --- |
| amd64, or mixed amd64 + arm64 | defaults (`slicer.mode=deployment`) | The slicer gets its own Deployment on an amd64 node; the app runs on any node. A NetworkPolicy lets only the app reach the slicer. |
| amd64, one Pod wanted | `--set slicer.mode=sidecar` | The slicer runs inside the app's Pod. That pins the Pod to amd64. |
| arm64 only (e.g. Raspberry Pi) | `--set slicer.enabled=false` | No slicer; the app hides the slice controls. |

Check it with `kubectl -n kobra get pods -o wide`. In deployment mode the slicer Pod is called `kobra-kobra-lan-monitor-slicer-…`.

**Ingress, persistence, login settings and all other values:** see the [chart README](charts/kobra-lan-monitor/README.md).

**Upgrade:** `helm upgrade kobra charts/kobra-lan-monitor -n kobra`, or the OCI chart with a new `--version`.

**Uninstall:** `helm uninstall kobra -n kobra`. The PVC with your settings is kept on purpose. Delete it with `kubectl -n kobra delete pvc -l app.kubernetes.io/instance=kobra`.

## Built-in slicer

The optional slicer runs the official [Anycubic Slicer Next](https://www.anycubic.com/pages/anycubic-slicer-next) Linux package headless, so you can slice STL, STEP and 3MF files straight into the print queue. To deploy it, see [Docker](#with-the-built-in-slicer-amd64-only) or [Kubernetes](#running-on-kubernetes-helm).

**When the slicer is on.** The app setting `Slicer__Enabled` decides:

| Value | Slicer function |
| --- | --- |
| `auto` (default) | On when the app runs on amd64, off otherwise. |
| `true` | Always on. Use this when the slicer runs on another amd64 machine or node. The Helm chart sets this. |
| `false` | Always off. |

The slicer must also be reachable on `Slicer__Url`. Without a reachable slicer, **Queue** hides the slice controls.

**Choosing profiles.** The first time **Queue** finds the sidecar, it asks which Anycubic Slicer Next profiles this printer uses:
- the printer model, suggested from the printer's name;
- one or more nozzles;
- the process profiles (layer heights), with the *Standard* ones ticked by default;
- the filament profiles, with Anycubic's own filaments for that nozzle ticked by default.

Only profiles Slicer Next lists as selectable and that suit the chosen nozzles are offered. You can choose **Set up later**, and change the choice at any time with **Choose profiles**. Each printer keeps its own choice.

**Slicing.** Use **Choose model** on **Queue**:
- **STL or STEP** (`.step`/`.stp`) slices with the printer, process and filament profile you pick from your selection. The app remembers the last combination per printer. Without a selection, the fixed default is used: Kobra 3 Max with a 0.4 mm nozzle, 0.20 mm Standard and Anycubic PLA. STEP models are meshed with Gmsh first.
- **A 3MF project** slices with its own saved settings. Choose one plate or **All plates**: every plate becomes its own queue job. When the app knows the active printer's model, a project for another model asks for confirmation first. Mesh-only 3MF files must be saved as a project or exported to STL. Projects with post-processing scripts are refused.
- **A sliced `.gcode.3mf`** goes straight into the queue, one job per plate. That also works without the slicer, via **Add G-code to queue** or the OctoPrint-compatible `/api/files/local`.

Models can be up to 100 MB. Slice jobs run one at a time. The resulting G-code joins the selected printer's queue **on hold**. The slice card then shows a preview: a thumbnail, the estimated time, the layer count and the filament used per filament (length and weight). **Add to queue** releases it, after which it follows the **Plate is clear** rule. **Discard** removes it, and **Layers** opens a layer viewer in the browser (isometric or top view, works on a phone). If the sidecar's profile bundle no longer has a profile you selected, **Queue** says so.

**Thumbnails.** Slicer Next's command line can't render thumbnails (no OpenGL), so for G-code without an embedded thumbnail the app renders one from the toolpath. It uses each tool's filament colour when the G-code provides it. This also applies to G-code uploaded from other slicers.

**Importing profiles.** In **Choose profiles → Imported profiles**, **Import profiles** takes process or filament profiles exported from Anycubic Slicer Next: a single `.json` file, or a `.zip` such as a preset bundle. A profile must be based on an Anycubic process or filament profile in the sidecar's bundle. The sidecar checks it, and refuses unknown base profiles, printer profiles, post-processing scripts, settings of the wrong type and profiles that suit none of the printers. Settings Slicer Next doesn't know are ignored and listed. Imported profiles appear in the profile lists marked *imported*. They are kept in `/app/data/slicer-imports` as exported, so they survive app and sidecar updates, and are applied on top of the current version of their base profile each time you slice. **Delete** removes one; printers then stop offering it.

**Slice options.** **Options** changes the most-used settings on top of the chosen profile for STL and STEP: layer height, walls, top and bottom layers, infill density and pattern, supports (on/off, normal or tree, build plate only), brim type and width, auto-arrange and auto-orient. Empty fields keep the profile's value, which is shown greyed out. **Save preset** stores the current options under a name, shared by all printers (in `settings.json`). 3MF projects keep their own settings, so options don't apply to them.

**Custom profiles.** **Edit profile** saves changed JSON settings under your own name, in `/app/data/slicer-profiles`. A custom profile replaces the chosen profiles for STL and STEP, and the project settings for a 3MF.

**Updates.** At startup and every 24 hours the slicer checks Anycubic's APT index. **Queue** shows when a newer profile bundle is available. It arrives with a newer slicer image, or when you rebuild it.

**Troubleshooting.**
- If the slice controls are missing, check `Slicer__Enabled` and the slicer's logs.
- If the slicer is killed, reduce model complexity or raise its memory limit.
- For a timeout on a multi-plate project, slice one plate at a time.

**Bundled version and source.** The default slicer build bundles Anycubic Slicer Next 2.0.0.7, licensed under the GNU AGPL v3 (`/usr/LICENSE.txt` in the image). The image records its installed Debian package version in `/etc/anycubic-slicer-version` and includes a source notice at `/usr/share/doc/kobra-slicer/NOTICE`. The [upstream source repository](https://github.com/ANYCUBIC-3D/AnycubicSlicerNext) publishes [tags](https://github.com/ANYCUBIC-3D/AnycubicSlicerNext/tags). We could not verify a corresponding tag or revision for the 2.0.0.7 binary. The MIT-licensed adapter and the [image build files](docker/slicer/) are in this repository.

## Known limitations

- Currently Windows-only, due to the bundled `ffmpeg.exe` dependency for the camera stream. A Linux build would need its own ffmpeg binary and a small path change in `CameraStreamHandler.cs`.
- This reverse-engineers an undocumented protocol. Anycubic firmware updates could change or break it at any time without warning.
- Only tested against a Kobra 3 Max. Other Kobra 3-generation printers (K3, KS1, KS1 Max) use the same protocol family per the documented model IDs, but haven't been personally verified.
- No raw G-code injection (homing, arbitrary M/G-codes) — Anycubic's stock LAN protocol simply doesn't expose that. It only exists via Rinkhals' Moonraker bridge on custom firmware.

## How this got built

I've spent decades working in IT, and yes, I do use AI (Claude) heavily to write the code in this project — whole features that would've taken weeks or months by hand come together in minutes to hours instead. No apology for that. What's mine is the experience behind every decision: what was actually worth building, telling a real fix apart from one that just sounds plausible, and the judgment to verify every claim against the real printer before it shipped, not take it on faith from a chatbot. The typing speed was never the hard part.

## Credit / prior art

The protocol groundwork here was independently reverse-engineered, then cross-checked against and refined using:
- [rvanderp3/kobra-connect](https://github.com/rvanderp3/kobra-connect) — the most complete public MQTT command reference found
- [SlimQuiggle/KobraCache](https://github.com/SlimQuiggle/KobraCache) — confirmed the file list/delete command shape independently, working live against a Kobra S1

## License

MIT — see [LICENSE](LICENSE).
