<img src="wwwroot/logo.svg" alt="" width="72">

# Kobracharmer

Run your Anycubic Kobra from the browser: watch the print, dry filament, and queue the next job. Kobracharmer talks to the printer over your own network, with the same local protocol as Anycubic Slicer Next. It needs no cloud account and no Anycubic app.

**[Use it at your own risk](#use-at-your-own-risk).** This is a hobby project, not made or endorsed by Anycubic.

![The Print page during a print, while the ACE dries filament](docs/images/dashboard.png)

*Screenshots use sample data and a drawn camera picture.*

## What it does

- **Follow the print.** Live camera, time left, temperatures, and how far the print is. Pause or stop from any device.
- **Know your spools.** What each ACE slot holds and about how many grams are left. Click a spool to set its weight, material and colour. [ACE guide](docs/ace.md#changing-a-spool)
- **Never run out halfway.** A job that needs more filament than the spool holds waits, and says so. With the automatic refill of the ACE on, other spools of the same material and colour count too.
- **Dry filament.** Presets per material for ACE Pro and ACE 2 Pro, with the time left next to the print. See the humidity and temperature in the ACE, now and over the last week. [ACE guide](docs/ace.md)
- **Queue prints.** By default you press **Plate is clear** before the next job starts. Once you have calibrated and tested the plate camera, it can do that for you: when it sees an empty plate, the next job starts by itself. [Queue guide](docs/queue.md)
- **Print from your slicer.** Send jobs from OrcaSlicer, PrusaSlicer or Cura, and sync the ACE slots to OrcaSlicer. [Slicer guide](docs/slicers.md)
- **Slice in the browser.** Upload STL, STEP or 3MF and slice with the built-in OrcaSlicer. [Built-in slicer](docs/built-in-slicer.md)
- **Automate.** Home Assistant finds the printer through MQTT and shows its camera live, and there is a REST API. [Home Assistant](docs/home-assistant.md), [API](docs/api.md)
- **Make it yours.** Light or dark, six colour schemes or your own colour. It works on a phone too.

<table>
  <tr>
    <td width="68%"><img src="docs/images/queue.png" alt="The print queue with a job waiting for an empty plate"></td>
    <td><img src="docs/images/phone.png" alt="The Print page on a phone"></td>
  </tr>
</table>

<table>
  <tr>
    <td width="50%"><img src="docs/images/spool.png" alt="Setting the weight, material and colour of a spool"></td>
    <td width="50%"><img src="docs/images/climate.png" alt="Humidity and temperature in the ACE over a day, with the drying time marked"></td>
  </tr>
</table>

## Quick start

```sh
docker run -d --name kobracharmer -p 8899:8899 -v kobra-data:/app/data ghcr.io/gwiersma/kobracharmer:latest
```

1. Turn on **LAN mode** on the printer.
2. Open `http://<host>:8899`.
3. Enter the printer's IP address, and choose a username and password for this app. The setup guide then takes you through the camera, the plate check, your slicer and Home Assistant.

For Compose, the built-in slicer and Kubernetes, see [Installation](docs/installation.md).

Do you use `kobra-lan-monitor`? That is the old name of this app. See [how to move](docs/installation.md#moving-from-kobra-lan-monitor).

## Supported printers

| Printer | Status |
|---|---|
| Kobra S1 Max with ACE Pro (model 20029) | Used daily with this app: status, camera, queue, ACE, drying, plate check. |
| Kobra 3 Max | Where the project started. The original protocol work was done on it. |
| Kobra 3, Kobra S1 | Same protocol family, but not tested. |

The printer must be reachable on your network in **LAN mode** (the connection Slicer Next uses). The app needs these ports on the printer: `18910` (handshake, control and uploads), `9883` (MQTT over TLS) and `18088` (camera).

## Documentation

| Guide | What is in it |
|---|---|
| [Installation](docs/installation.md) | Docker, Compose, Helm, cameras, development |
| [Dashboard](docs/dashboard.md) | The Print and Files pages |
| [ACE Pro](docs/ace.md) | Slots, drying, mapping filament |
| [Print queue](docs/queue.md) | Plate rule, camera check, jobs |
| [Slicers](docs/slicers.md) | OrcaSlicer, PrusaSlicer, Cura |
| [Built-in slicer](docs/built-in-slicer.md) | Slicing in the browser, profiles |
| [Home Assistant](docs/home-assistant.md) | MQTT discovery, automations |
| [REST API](docs/api.md) | Endpoints and examples |
| [Login options](docs/login.md) | Local login, single sign-on, recovery |
| [Upkeep](docs/maintenance.md) | Statistics, costs, nozzle, spools |
| [Settings](docs/advanced.md) | Plate camera, login, Home Assistant, diagnostics |
| [Security updates](docs/security.md) | Scans and rebuilt images |

## Use at your own risk

Kobracharmer controls a machine with hot parts, moving parts and heaters, over a protocol that Anycubic has not documented. It can contain mistakes, and it can stop working or behave differently after a firmware update.

- **You use it at your own risk.** The software comes as is, without any warranty. As far as the law allows, the authors and contributors are not liable for any damage or loss from using it, such as failed prints, wasted filament, a damaged printer, fire, injury or lost data. The [LICENSE](LICENSE) has the full terms.
- **Do not rely on it for safety.** It does not replace the printer's own protections, a smoke detector, or your own supervision. A stop button in a browser can fail: know how to switch the printer off at the machine.
- **Starting prints by itself is your choice.** The plate camera can be wrong. Only turn that on after you have tested it yourself, and stay near the printer.
- **Keep it on your own network.** Whoever can log in controls your printer. See [Security](docs/security.md). Found a security problem? [Report it privately](SECURITY.md).
- **Warranty of your printer:** check with Anycubic whether software from others affects it.

## Known limitations

- This uses an undocumented protocol. A firmware update can change or break it without warning.
- Files on a USB drive can only be started on the printer's own screen.
- No raw G-code (homing, arbitrary M/G-codes): the stock LAN protocol doesn't offer it. Only custom firmware such as Rinkhals has that.
- No firmware updates or update notifications: the printer doesn't report available updates over LAN, and Anycubic publishes no list the app could check (see #91). Update on the printer's own screen.
- One printer is connected at a time.
- ACE slot mapping at print start follows community captures and is being verified on a printer.

## Languages

English, Dutch, German, French and Spanish. Choose one on the first start or under **Settings → Language**. Names in Home Assistant and the API stay in English.

## Contributing

Bug reports, ideas and reports on other Kobra models are welcome: [open an issue](https://github.com/gwiersma/kobracharmer/issues/new/choose). Want to change the code? Read [CONTRIBUTING.md](CONTRIBUTING.md) first.

## Origin and credits

Kobracharmer started as a fork of [A-to-PC/kobra-lan-monitor](https://github.com/A-to-PC/kobra-lan-monitor), built during Kobra 3 Max ownership, and now goes its own way. See [Kobra 3 Max: The Long Way Round](https://github.com/A-to-PC/Kobra-3-Max-Journey) for that story. Added since then: the print queue, the built-in slicer, slicer and OrcaSlicer integration, the ACE features, Home Assistant, single sign-on, Docker and Helm.

The protocol work was reverse-engineered independently and cross-checked against:
- [rvanderp3/kobra-connect](https://github.com/rvanderp3/kobra-connect), the most complete public MQTT command reference;
- [SlimQuiggle/KobraCache](https://github.com/SlimQuiggle/KobraCache), which confirmed the file list/delete commands on a Kobra S1;
- Rinkhals, Kobralink and kobracontrol captures, for the ACE slot mapping.

## License

MIT, see [LICENSE](LICENSE). Kobracharmer is not made or endorsed by Anycubic.
