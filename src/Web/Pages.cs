namespace Kobracharmer;

public static class Pages
{
    private const string Style = """
        <style>
          :root {
            --bg: #e3e9e6; --card: #f8faf9; --text: #16211f; --muted: #4b5b57;
            --border: #c3ceca; --accent: #0a6468; --on-accent: #ffffff; --bad: #b3261e;
          }
          @media (prefers-color-scheme: dark) {
            :root {
              --bg: #18211f; --card: #212c2a; --text: #e6eeeb; --muted: #a3b4af;
              --border: #3b4a47; --accent: #72c9c5; --on-accent: #0c2020; --bad: #ff9289;
            }
          }
          * { box-sizing: border-box; }
          body {
            margin: 0; min-height: 100vh; display: flex; align-items: center; justify-content: center;
            font-family: -apple-system, Segoe UI, Roboto, Arial, sans-serif; background: var(--bg); color: var(--text);
          }
          .card { background: var(--card); border: 1px solid var(--border); border-radius: 10px; padding: 28px; width: 340px; max-width: calc(100vw - 24px); }
          input, select, button { min-height: 44px; font-size: 1rem; font-family: inherit; }
          h1 { font-size: 1.2rem; margin: 0 0 4px; }
          p.sub { color: var(--muted); margin: 0 0 20px; font-size: 0.85rem; }
          label { display: block; font-size: 0.8rem; color: var(--muted); margin: 12px 0 4px; }
          input, select {
            width: 100%; padding: 8px 10px; border-radius: 6px; border: 1px solid var(--border);
            background: var(--bg); color: var(--text); font-size: 0.95rem;
          }
          button {
            width: 100%; margin-top: 20px; padding: 10px; border-radius: 6px; border: none;
            background: var(--accent); color: var(--on-accent); font-weight: 600; font-size: 0.95rem; cursor: pointer;
          }
          .error { color: var(--bad); font-size: 0.85rem; margin-top: 12px; }
          .hint { display: block; color: var(--muted); font-size: 0.8rem; margin: 8px 0 0; }
          .hint code { word-break: break-all; }
          label.choice { display: flex; gap: 10px; align-items: flex-start; color: var(--text); font-size: 0.9rem; margin: 8px 0; cursor: pointer; }
          label.choice input { width: auto; min-height: 0; margin-top: 3px; }
          label.choice small { color: var(--muted); }
          button.secondary { background: transparent; color: var(--accent); border: 1px solid var(--border); }
          .or { text-align: center; color: var(--muted); font-size: 0.8rem; margin: 16px 0 -8px; }
          [hidden] { display: none !important; }
        </style>
        """;

    private static string Enc(string? s) => System.Net.WebUtility.HtmlEncode(s ?? "");

    private static string ErrorBlock(string? error) =>
        error != null ? $"<div class=\"error\">{Enc(error)}</div>" : "";

    /// <summary>One-time setup: printer + how people log in. Fields depend on the chosen mode.</summary>
    public static string Setup(EffectiveAuth auth, string language, string? error = null)
    {
        var modeFixed = auth.FromEnvironment.Contains("Mode") || auth.ForcedLocal;
        string Radio(AuthMode m, string title, string text) => $$"""
            <label class="choice"><input type="radio" name="authMode" value="{{m.ToString().ToLowerInvariant()}}" {{(auth.Mode == m ? "checked" : "")}} {{(modeFixed && auth.Mode != m ? "disabled" : "")}}>
              <span><b>{{title}}</b><br><small>{{text}}</small></span></label>
            """;
        var oidcFromEnv = auth.OidcConfigured && auth.FromEnvironment.Contains("Oidc:Authority");
        return $$"""
        <!DOCTYPE html><html><head><meta charset="UTF-8"><link rel="icon" type="image/png" href="/favicon.png?v=2"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Set up Kobracharmer</title><script src="/language.js?lang={{language}}"></script>{{Style}}</head>
        <body>
          <div class="card">
            <h1>Set up Kobracharmer</h1>
            <p class="sub">First the printer's address and how you log in. The setup guide takes you through the rest.</p>
            <form method="post" action="/setup">
              <label for="language">Language</label>
              <select id="language" name="language">{{string.Concat(Languages.All.Select(l => $"<option value=\"{l.Key}\"{(l.Key == language ? " selected" : "")}>{l.Value}</option>"))}}</select>

              <label>Printer IP address</label>
              <input name="printerHost" placeholder="192.168.1.50" required>

              <label>Login{{(modeFixed ? " (set by environment variable)" : "")}}</label>
              {{Radio(AuthMode.Local, "Username and password", "A login form. The default.")}}
              {{Radio(AuthMode.Basic, "HTTP Basic auth", "The browser asks for the username and password.")}}
              {{Radio(AuthMode.Oidc, "Single sign-on (OIDC)", "Authentik, Keycloak, Authelia, Zitadel, Google…")}}
              {{Radio(AuthMode.None, "No login", "Only on a trusted network, or behind a proxy that does its own login.")}}

              <div id="local">
                <label>Choose a username</label>
                <input name="username" autocomplete="username">
                <label>Choose a password</label>
                <input name="password" type="password" autocomplete="new-password">
                <small id="localHint" class="hint">Optional with single sign-on: a fallback login if your provider is down.</small>
              </div>

              <div id="oidc">
                {{(oidcFromEnv ? $"<p class=\"hint\">Provider set by environment variables: {Enc(auth.Authority)}</p>" : $$"""
                <label>Issuer / authority URL</label>
                <input name="oidcAuthority" placeholder="https://auth.example.com/application/o/kobra/" value="{{Enc(auth.Authority)}}">
                <label>Client ID</label>
                <input name="oidcClientId" value="{{Enc(auth.ClientId)}}">
                <label>Client secret</label>
                <input name="oidcClientSecret" type="password" autocomplete="off">
                <label>Required claim (optional)</label>
                <input name="oidcRequiredClaim" placeholder="groups=kobra" value="{{Enc(auth.RequiredClaimValue == null ? null : auth.RequiredClaimType + "=" + auth.RequiredClaimValue)}}">
                <label>Provider name on the login button</label>
                <input name="oidcDisplayName" value="{{Enc(auth.DisplayName)}}">
                <small class="hint">Redirect URI to register at your provider: <code id="redirectUri"></code></small>
                """)}}
              </div>

              <p id="noneWarn" class="error">Anyone who can reach this address can control your printer.</p>

              <button type="submit">Continue</button>
              {{ErrorBlock(error)}}
            </form>
          </div>
          <script>
            document.getElementById('language').addEventListener('change', event => location.assign('/setup?lang=' + event.target.value));
            const publicUrl = {{System.Text.Json.JsonSerializer.Serialize(auth.PublicUrl)}};
            const ru = document.getElementById('redirectUri');
            if (ru) ru.textContent = (publicUrl || location.origin) + '/signin-oidc';
            function update() {
              const mode = document.querySelector('input[name=authMode]:checked')?.value || 'local';
              document.getElementById('local').hidden = mode === 'none';
              document.getElementById('localHint').hidden = mode !== 'oidc';
              document.getElementById('oidc').hidden = mode !== 'oidc';
              document.getElementById('noneWarn').hidden = mode !== 'none';
              for (const n of ['username', 'password']) document.querySelector(`input[name=${n}]`).required = mode === 'local' || mode === 'basic';
            }
            document.querySelectorAll('input[name=authMode]').forEach(r => r.addEventListener('change', update));
            update();
          </script>
        </body></html>
        """;
    }

    public static string Login(EffectiveAuth auth, string? error = null, string? notice = null)
    {
        var showOidc = auth.Mode == AuthMode.Oidc && auth.OidcConfigured;
        var form = auth.LocalFormEnabled ? $$"""
            <form method="post" action="/login">
              <label>Username</label>
              <input name="username" required {{(showOidc ? "" : "autofocus")}}>
              <label>Password</label>
              <input name="password" type="password" required>
              <button type="submit" class="{{(showOidc ? "secondary" : "")}}">Log in</button>
            </form>
            """ : "";
        return $$"""
        <!DOCTYPE html><html><head><meta charset="UTF-8"><link rel="icon" type="image/png" href="/favicon.png?v=2"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>Log in - Kobracharmer</title><script src="/language.js"></script>{{Style}}</head>
        <body>
          <div class="card">
            <h1>Kobracharmer</h1>
            <p class="sub">Log in to view the printer dashboard.</p>
            {{(auth.ForcedLocal ? "<p class=\"hint\">Auth__ForceLocal is set: only the local login is active. Remove it once single sign-on works again.</p>" : "")}}
            {{(notice != null ? $"<p class=\"hint\">{Enc(notice)}</p>" : "")}}
            {{(showOidc ? $"<form method=\"get\" action=\"/login/oidc\"><button type=\"submit\">Log in with {Enc(auth.DisplayName)}</button></form>" : "")}}
            {{(showOidc && auth.LocalFormEnabled ? "<div class=\"or\">or</div>" : "")}}
            {{form}}
            {{ErrorBlock(error)}}
          </div>
        </body></html>
        """;
    }

    public static string AccessDenied(string? user) => $$"""
        <!DOCTYPE html><html><head><meta charset="UTF-8"><link rel="icon" type="image/png" href="/favicon.png?v=2"><meta name="viewport" content="width=device-width, initial-scale=1">
        <title>No access - Kobracharmer</title><script src="/language.js"></script>{{Style}}</head>
        <body>
          <div class="card">
            <h1>No access</h1>
            <p class="sub">{{(user != null ? $"You are logged in as <b>{Enc(user)}</b>, but that" : "That")}} account isn't allowed to use this dashboard. Ask the admin to add you to the right group.</p>
            <form method="get" action="/login"><button type="submit">Back to login</button></form>
          </div>
        </body></html>
        """;
}
