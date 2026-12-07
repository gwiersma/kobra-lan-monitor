# kobra-lan-monitor Helm chart

Runs [Kobra LAN Monitor](https://github.com/gwiersma/kobra-lan-monitor) on Kubernetes: one pod, a PVC for settings and the print queue, a Service, and an optional Ingress.

## Install

From the OCI registry (every release `vX.Y.Z` publishes chart `X.Y.Z`, using image tag `X.Y.Z`):

```
helm install kobra oci://ghcr.io/gwiersma/charts/kobra-lan-monitor --version <X.Y.Z> -n kobra --create-namespace
```

Or from a checkout of the repo (uses the `edge` image):

```
helm install kobra charts/kobra-lan-monitor -n kobra --create-namespace
kubectl -n kobra port-forward svc/kobra-kobra-lan-monitor 8899:8899
```

Then open http://localhost:8899/ and complete the setup form.

With an Ingress (ingress-nginx example):

```
helm install kobra charts/kobra-lan-monitor -n kobra --create-namespace \
  --set ingress.enabled=true \
  --set ingress.className=nginx \
  --set 'ingress.hosts[0].host=kobra.home.lan' \
  --set 'ingress.hosts[0].paths[0].path=/' \
  --set 'ingress.hosts[0].paths[0].pathType=Prefix' \
  --set-string 'ingress.annotations.nginx\.ingress\.kubernetes\.io/proxy-body-size=2g'
```

## Things to know

- **Network:** the pod must reach the printer on your LAN. It only makes outgoing HTTP + MQTT connections, so `hostNetwork` isn't needed. Your cluster network just has to route to the printer's IP.
- **One replica:** there is always exactly one replica (`strategy: Recreate`). State is a local JSON file on the PVC.
- **Uploads:** G-code uploads go through the Ingress. Raise the proxy body size and timeouts (see the commented annotations in `values.yaml`), or uploads of large prints fail.
- **Persistence:** the PVC has `helm.sh/resource-policy: keep`, so `helm uninstall` keeps your settings and queued files. Delete the PVC by hand to remove them.
- **Security context:** runs as the non-root `app` user (1654) with a read-only root filesystem; `/tmp` is an `emptyDir`.

## Values

| Key | Default | Description |
|---|---|---|
| `image.repository` | `ghcr.io/gwiersma/kobra-lan-monitor` | Image (linux/amd64 + linux/arm64) |
| `image.tag` | chart `appVersion` | Image tag |
| `env` | `{QueryIntervalSeconds: "2"}` | App settings as environment variables |
| `extraEnv` | `[]` | Extra env entries (e.g. from a Secret) |
| `persistence.enabled` | `true` | Create/use a PVC for `/app/data` |
| `persistence.existingClaim` | `""` | Use this PVC instead of creating one |
| `persistence.storageClass` | `""` | Storage class (cluster default when empty) |
| `persistence.size` | `2Gi` | PVC size, which also holds queued G-code |
| `service.type` / `service.port` | `ClusterIP` / `8899` | Service |
| `ingress.*` | disabled | Standard Ingress settings |
| `auth.mode` | `""` | `local`, `basic`, `oidc` or `none`; empty = what was chosen in the setup form |
| `auth.publicUrl` | `""` | External URL, used for the OIDC redirect URI |
| `auth.forceLocal` | `false` | Recovery: force the local login form |
| `auth.oidc.authority` / `clientId` | `""` | OIDC provider |
| `auth.oidc.existingSecret` / `existingSecretKey` | `""` / `client-secret` | Secret holding the OIDC client secret |
| `auth.oidc.scopes` / `requiredClaim` / `displayName` / `allowLocalLogin` | `""` | See the main README, "Login options" |
| `resources` | `{}` | Pod resources |
| `podSecurityContext` / `securityContext` | non-root, read-only root FS | Security settings |
| `nodeSelector`, `tolerations`, `affinity` | empty | Scheduling |

## Slicer

Enable the optional Anycubic Slicer Next sidecar with `--set slicer.enabled=true`. Anycubic only
publishes Slicer Next for amd64, so the slicer always runs on an amd64 node (`kubernetes.io/arch: amd64`):

- `slicer.mode=sidecar` (default) runs it in the monitor Pod. That pins the whole Pod to amd64 nodes.
  The slicer listens on 127.0.0.1 only.
- `slicer.mode=deployment` gives it its own Deployment and ClusterIP Service on port 8080. The monitor
  itself can then run on any node, including arm64. A NetworkPolicy lets only the monitor Pods reach
  the slicer (`slicer.networkPolicy`).

No slicer image is published yet. Build `docker/slicer/Dockerfile` for linux/amd64, push it to your
own registry, and set `slicer.image.repository` and `slicer.image.tag`.

| Value | Default | Description |
| --- | --- | --- |
| `slicer.enabled` | `false` | Create the slicer container and wire up the monitor. |
| `slicer.mode` | `sidecar` | `sidecar` in the monitor Pod or a separate `deployment`. |
| `slicer.image.repository` | `ghcr.io/gwiersma/kobra-lan-monitor-slicer` | Slicer image repository. |
| `slicer.image.tag` | Chart appVersion | Pin an image tag if needed. |
| `slicer.image.pullPolicy` | `IfNotPresent` | Kubernetes image pull policy. |
| `slicer.timeoutSeconds` | `120` | Monitor's slice timeout in seconds. |
| `slicer.maxSliceTime` | `120` | Sidecar's CLI deadline and maximum time per plate, in seconds. |
| `slicer.maxTriangles` | `1000000` | CLI triangle limit per plate. |
| `slicer.resources` | 500m CPU and 512Mi memory requested, 4 CPU and 2Gi limited | Kubernetes container resource settings. |
| `slicer.tmpSize` | `2Gi` | Size limit of the slicer's scratch space. |
| `slicer.networkPolicy` | `true` | In `deployment` mode, only let the monitor Pods reach the slicer. |
| `slicer.nodeSelector` and `slicer.tolerations` | Empty | Scheduling options for `deployment` mode. `kubernetes.io/arch: amd64` is always added. |
