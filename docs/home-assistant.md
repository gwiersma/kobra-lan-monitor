# Home Assistant (MQTT Discovery)

The easiest way: the app publishes the printer and queue to your MQTT broker, and Home Assistant creates the device and entities by itself. No custom component or YAML needed.

1. In Home Assistant, install the **Mosquitto broker** add-on (or use any broker) and the **MQTT** integration. Create a broker user for this app.
2. In the dashboard, open **Settings → Home Assistant**: tick *Enabled*, fill in the broker host (e.g. `homeassistant.local`), port `1883`, and the username and password. Save. The card shows "Connected to the broker" or the error.
3. A device named after your printer appears under *Settings → Devices & services → MQTT*.

Entities, per printer profile (only the active printer gets live updates):

| Type | Entities |
|---|---|
| Sensors | Status, Progress, Current layer, Total layers, Time remaining, Time elapsed, File, Nozzle temperature/target, Bed temperature/target, Fan speed, Queue waiting, Next in queue |
| Binary sensors | Printer connected, Printing, Queue paused, Plate clear, Plate needs clearing, Not enough filament (message as attribute) |
| Buttons | Pause print, Resume print, Stop print (same as Stop on the dashboard), Plate is clear |
| Switch | Light |
| Select | Print speed (Silent, Standard, Sport) |
| Image | Print preview (thumbnail of the current or last file, from the printer) |
| ACE | Temperature, Humidity, Active slot, Slot 1–4 (material; colour, remaining % and ready as attributes), Slot 1–4 remaining (%), Run-out refill, Drying, Drying temperature/remaining, Drying preset, Start/Stop drying |
| Statistics | Prints, Failed prints, Total print time, Filament used, Filament cost, Filament through nozzle, Abrasive filament through nozzle, Nozzle replaced (button). See [Maintenance tab](maintenance.md) |
| Movement | Move X−/X+, Y−/Y+, Move plate up (Z−) / down (Z+) (buttons), Move step (1, 5 or 10 mm, for those buttons), Home X, Y and Z. Same rules as the dashboard: only an idle printer, one move at a time, none during calibration |
| Plate camera | Plate camera (empty, object or unknown; changed %, time and message as attributes), Check plate with camera (button), Plate camera calibration (status; phase, height, pictures and range as attributes), Calibrate plate camera, Stop plate camera calibration. **Calibrate plate camera** is disabled until you enable it in Home Assistant: it moves the plate over its whole height, so the plate and the space above and under it must be empty |

Notes:
- **Availability:** printer entities go *unavailable* when the printer is offline, and everything does when the app stops (MQTT last will).
- **Publishing:** state is published only when something changes, and retained.
- **Statistics** have their own topic (`kobracharmer/<printer id>/statistics`) and stay available while the printer is offline.
- **Plate is clear:** the button follows the same rules as in the web UI; it's refused while the printer is busy or offline.
- **More ACE units** appear by themselves once the printer reports them, with the same entities under their own number (*ACE 2 temperature*, *ACE 2 start drying*). The first one keeps the names without a number. An ACE that is gone keeps its entities, which then read *unknown*.
- **Start drying** dries that one ACE. It uses the preset for the loaded materials (the most heat-sensitive one wins), or 50 °C for 8 hours when none is known. Slots are numbered 1–4, as on the printer.
- **Broker problems:** a wrong or unreachable broker never blocks the app. It retries with backoff (5 s up to 5 min).

Docker/Helm: `HomeAssistant__Enabled=true`, `HomeAssistant__Host`, `HomeAssistant__Port`, `HomeAssistant__Username`, `HomeAssistant__Password`, `HomeAssistant__UseTls`, `HomeAssistant__DiscoveryPrefix` (default `homeassistant`), `HomeAssistant__BaseTopic` (default `kobracharmer`). Environment variables win over the settings page. In Helm, put the plain values under `env:` and the password in `extraEnv` from a Secret.

**Camera:** add a *Generic Camera* with the stream source URL `http://<kobra address>:8899/api/stream.ts?token=<API token>` (token from the Queue page; see below). This is the printer's own H.264 video, which Home Assistant can show over WebRTC, so it starts fast and has little delay. Do not use `stream.mjpg` as the stream source: browsers can't play that over WebRTC, and Home Assistant falls back to something much slower. For an *MJPEG IP Camera*, `stream.mjpg` is the right URL.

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
