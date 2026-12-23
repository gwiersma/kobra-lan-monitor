# Installation

## Docker (Linux, NAS, Raspberry Pi)

You need Docker with the Compose plugin. Download [`docker-compose.yml`](../docker-compose.yml) (or clone the repo) and run:

```sh
docker compose up -d
```

This pulls `ghcr.io/gwiersma/kobracharmer` (linux/amd64 and linux/arm64, so it also runs on a Raspberry Pi). Open `http://<host-ip>:8899` and complete the one-time setup form.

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
- **Coming from kobra-lan-monitor?** See [Moving from kobra-lan-monitor](#moving-from-kobra-lan-monitor).

Without Compose:

```sh
docker run -d --name kobracharmer -p 8899:8899 -v kobra-data:/app/data ghcr.io/gwiersma/kobracharmer:latest
```

### With the built-in slicer

The [built-in slicer](built-in-slicer.md) runs in a second container, `ghcr.io/gwiersma/kobracharmer-slicer` (linux/amd64 and linux/arm64).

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
  ghcr.io/gwiersma/kobracharmer-slicer:latest
docker run -d --name kobracharmer --network kobra -p 8899:8899 -v kobra-data:/app/data \
  -e Slicer__Url=http://kobra-slicer:8080 ghcr.io/gwiersma/kobracharmer:latest
```

## Kubernetes (Helm)

The Helm chart runs the app with a PersistentVolumeClaim for settings and the print queue, a Service, and an optional Ingress. The built-in slicer is included and on by default.

Install from a checkout of this repo. This uses the `edge` images:

```sh
helm install kobra charts/kobracharmer -n kobra --create-namespace
kubectl -n kobra port-forward svc/kobra-kobracharmer 8899:8899
```

Then open http://localhost:8899/ and complete the setup form. Every release `vX.Y.Z` also publishes the chart to the OCI registry, using image tag `X.Y.Z`:

```sh
helm install kobra oci://ghcr.io/gwiersma/charts/kobracharmer --version <X.Y.Z> -n kobra --create-namespace
```

**The slicer on Kubernetes.** The slicer image is multi-arch, so it runs on amd64 and arm64 nodes. Pick the mode that fits your cluster:

| Wanted | Values | Result |
| --- | --- | --- |
| Separate Pod (default) | `slicer.mode=deployment` | The slicer gets its own Deployment; a NetworkPolicy lets only the app reach it. Use `slicer.nodeSelector` to keep slicing off small nodes. |
| One Pod | `--set slicer.mode=sidecar` | The slicer runs inside the app's Pod. |
| No slicer | `--set slicer.enabled=false` | The app hides the slice controls. |

Check it with `kubectl -n kobra get pods -o wide`. In deployment mode the slicer Pod is called `kobra-kobracharmer-slicer-…`.

**Ingress, persistence, login settings and all other values:** see the [chart README](../charts/kobracharmer/README.md).

**Upgrade:** `helm upgrade kobra charts/kobracharmer -n kobra`, or the OCI chart with a new `--version`.

**Uninstall:** `helm uninstall kobra -n kobra`. The PVC with your settings is kept on purpose. Delete it with `kubectl -n kobra delete pvc -l app.kubernetes.io/instance=kobra`.

## Development

The ASP.NET Core entry point is `Program.cs`. Application code is grouped by feature under `src/`, the dashboard assets are under `wwwroot/`, and the headless slicer lives under `docker/slicer/`. Deploy with the Docker image or the Helm chart; running from source is for development.

Requirements: the .NET 10 SDK and ffmpeg on the `PATH` (or set `FfmpegPath`).

```sh
dotnet run -- --HttpPort=8899
dotnet test tests/Kobracharmer.Tests
```

- Settings go to `KOBRA_LAN_MONITOR_DATA_DIR` (in the container: `/app/data`). Without it, they go to the per-user data folder (`~/.local/share/KobraLanMonitor` on Linux).
- **A second, isolated instance** (for example against a test printer): set `KOBRA_LAN_MONITOR_DATA_DIR` to its own folder and give it another `--HttpPort`.

## Cameras

The printer's onboard camera works out of the box. A generic USB webcam on the printer also works on stock firmware:
- **Microsoft LifeCam HD-3000** (720p) works cleanly.
- **Razer Kiyo** (1080p by default) streams with a "doubled frame" artifact, also in Slicer Next, so it's the printer's video pipeline. A **720p webcam is the safer choice.**

Or skip the printer's camera and add a network (RTSP) camera per printer on the dashboard.

## Moving from kobra-lan-monitor

Kobracharmer is the new name of `gwiersma/kobra-lan-monitor`. Your settings, queue, login and statistics keep working.

- **Docker:** change the image to `ghcr.io/gwiersma/kobracharmer` (and `ghcr.io/gwiersma/kobracharmer-slicer`), and keep the same volumes. With Compose, run `docker compose up -d --remove-orphans` from the same folder, because the service has a new name too.
- **Helm:** the chart is now `oci://ghcr.io/gwiersma/charts/kobracharmer`. Set `nameOverride: kobra-lan-monitor` for an existing release. Without it, Kubernetes resources get new names and the app starts with an empty volume.
- **Home Assistant:** new installs use the MQTT topic `kobracharmer`; an existing install keeps its saved `kobra_lan_monitor`. To move, change **Base topic** under **Advanced → Home Assistant (MQTT)**, or set `HomeAssistant__BaseTopic=kobracharmer`, and allow the new topic in your broker's access rules. Entities keep their names and history, because those do not depend on the topic.
- **OrcaSlicer agent:** nothing changes. The file is still called `kobra_lan_monitor.py`.
- **Environment variables** keep their names, such as `KOBRA_LAN_MONITOR_DATA_DIR`.

Images and charts that were published under the old name stay available, but get no updates.
