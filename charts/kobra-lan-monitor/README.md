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
