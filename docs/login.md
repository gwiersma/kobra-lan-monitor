# Login options

You choose during setup, and can change it later under **Settings → Login and security**:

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
