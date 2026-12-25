# REST API

For scripts, or Home Assistant without MQTT: generate an API token on the **Queue** page (card "Home Assistant / API"). The token is separate from the slicer key: the slicer key can only upload, this one can control the printer. Every call needs `Authorization: Bearer <token>` (or `X-Api-Key: <token>`).

| Method | Path | What it does |
|---|---|---|
| GET | `/api/v1/status` | Printer and queue status (see below) |
| POST | `/api/v1/print/pause` | Pause the current print |
| POST | `/api/v1/print/resume` | Resume it |
| POST | `/api/v1/print/stop` | Stop the print (same as Stop on the dashboard) |
| POST | `/api/v1/light` | `{"on": true}` |
| POST | `/api/v1/temperature` | `{"nozzle": 210, "bed": 60}`, either or both (nozzle 0–300, bed 0–120). Answers once the printer confirms; 504 when it doesn't within 8 seconds |
| POST | `/api/v1/queue/plate-cleared` | Confirm the plate is empty, so the next queued job starts |
| POST | `/api/v1/queue/pause` / `/resume` | Pause or resume the queue |
| GET | `/api/stream.mjpg?token=<token>` | Camera as MJPEG (query token, because HA's MJPEG camera can't send headers) |
| GET | `/api/stream.ts?token=<token>` | Camera as H.264 video (MPEG-TS), for Home Assistant's *Generic Camera*, go2rtc or VLC |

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

`ace` has the first ACE unit (temperature, humidity, drying and slots) and `moreAces` a list with the others; `number` says which one it is.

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
