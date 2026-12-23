using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Kobracharmer;

/// <summary>Holds the auth configuration in effect; rebuilt when the settings change.</summary>
public class AuthState(AppSettings settings, IConfiguration config, IOptionsMonitorCache<OpenIdConnectOptions> oidcCache)
{
    private EffectiveAuth? _current;

    public EffectiveAuth Current => _current ??= EffectiveAuth.Resolve(settings.Auth, config);

    public BasicAuthVerifier Basic { get; } = new();

    /// <summary>Printer configured, and the chosen mode has what it needs to let someone in.</summary>
    public bool IsConfigured
    {
        get
        {
            var auth = Current;
            if (settings.ActivePrinter == null) return false;
            if (auth.NeedsLocalCredentials) return settings.HasLocalCredentials;
            if (auth.Mode == AuthMode.Oidc) return auth.OidcConfigured || settings.HasLocalCredentials;
            return true;
        }
    }

    /// <summary>Call after changing settings.Auth: re-resolves and makes OIDC pick up the new provider.</summary>
    public void Changed()
    {
        _current = null;
        oidcCache.TryRemove(AuthSetup.OidcScheme);
    }
}

public static class AuthSetup
{
    public const string OidcScheme = "oidc";

    internal static DirectoryInfo KeyDirectory()
    {
        var path = Path.Combine(AppSettings.DataDirectory, "keys");
        var directory = Directory.CreateDirectory(path);
        // The keys are stored unencrypted, like settings.json; keep them readable by the app only.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return directory;
    }

    public static void AddKobraAuth(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<AuthState>();
        // The keys that sign login cookies live in the data directory, so a new container (an update)
        // doesn't log everyone out (#53).
        builder.Services.AddDataProtection()
            // The app's first name, here and in the cookie: a new one makes everything protected so far unreadable.
            .SetApplicationName("KobraLanMonitor")
            .PersistKeysToFileSystem(KeyDirectory());
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "KobraLanMonitorAuth";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromDays(30);
                options.SlidingExpiration = true;
                options.LoginPath = "/login";
            })
            .AddOpenIdConnect(OidcScheme, _ => { });

        // Built from the current settings each time the options cache is cleared (AuthState.Changed),
        // so changing the provider in the UI needs no restart.
        builder.Services.AddSingleton<IConfigureOptions<OpenIdConnectOptions>>(sp =>
            new ConfigureNamedOptions<OpenIdConnectOptions>(OidcScheme, o => ConfigureOidc(o, sp.GetRequiredService<AuthState>().Current)));
    }

    private static void ConfigureOidc(OpenIdConnectOptions o, EffectiveAuth auth)
    {
        // Placeholders keep the handler valid while OIDC isn't set up; it's never challenged then.
        o.Authority = auth.Authority ?? "https://oidc.invalid";
        o.ClientId = auth.ClientId ?? "unconfigured";
        o.ClientSecret = auth.ClientSecret;
        o.RequireHttpsMetadata = o.Authority.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.UsePkce = true;
        // Query instead of form_post: the callback is then a top-level GET, so the correlation and
        // nonce cookies can be SameSite=Lax and work over plain http on a LAN.
        o.ResponseMode = OpenIdConnectResponseMode.Query;
        o.CorrelationCookie.SameSite = SameSiteMode.Lax;
        o.NonceCookie.SameSite = SameSiteMode.Lax;
        o.SaveTokens = true; // the id_token is needed as id_token_hint on logout
        o.GetClaimsFromUserInfoEndpoint = true;
        o.MapInboundClaims = false; // keep "groups", "preferred_username" etc. as the provider names them
        o.TokenValidationParameters.NameClaimType = "preferred_username";
        o.SignedOutRedirectUri = "/login?signedout=1";
        o.Scope.Clear();
        foreach (var scope in auth.Scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries)) o.Scope.Add(scope);
        if (!o.Scope.Contains("openid")) o.Scope.Add("openid");

        o.Events = new OpenIdConnectEvents
        {
            OnRedirectToIdentityProvider = ctx =>
            {
                if (auth.PublicUrl != null) ctx.ProtocolMessage.RedirectUri = auth.PublicUrl + o.CallbackPath;
                return Task.CompletedTask;
            },
            OnRedirectToIdentityProviderForSignOut = ctx =>
            {
                if (auth.PublicUrl != null) ctx.ProtocolMessage.PostLogoutRedirectUri = auth.PublicUrl + o.SignedOutCallbackPath;
                return Task.CompletedTask;
            },
            OnTicketReceived = ctx =>
            {
                var user = ctx.Principal!;
                if (!auth.HasRequiredClaim(user))
                {
                    var name = user.Identity?.Name ?? user.FindFirst("email")?.Value;
                    ctx.Response.Redirect("/access-denied" + (name != null ? "?user=" + Uri.EscapeDataString(name) : ""));
                    ctx.HandleResponse();
                    return Task.CompletedTask;
                }
                ((ClaimsIdentity)user.Identity!).AddClaim(new Claim(AuthClaims.Method, AuthClaims.Oidc));
                // A fixed session length (no sliding): after it, the user goes back through the provider.
                ctx.Properties!.IsPersistent = true;
                ctx.Properties.AllowRefresh = false;
                ctx.Properties.ExpiresUtc = DateTimeOffset.UtcNow.AddHours(auth.SessionHours);
                ctx.Properties.RedirectUri ??= "/";
                return Task.CompletedTask;
            },
            OnRemoteFailure = ctx =>
            {
                ctx.Response.Redirect("/login?error=" + Uri.EscapeDataString("Single sign-on failed: " + ctx.Failure?.Message));
                ctx.HandleResponse();
                return Task.CompletedTask;
            },
        };
    }

    /// <summary>The browser-login gate. Runs after machine auth (ApiAuth) and before everything else.</summary>
    public static void UseKobraAuth(this WebApplication app)
    {
        // Only the OIDC callback paths need the authentication middleware itself.
        app.UseWhen(ctx => ctx.Request.Path.StartsWithSegments("/signin-oidc") || ctx.Request.Path.StartsWithSegments("/signout-callback-oidc"),
            b => b.UseAuthentication());

        app.Use(async (context, next) =>
        {
            if (context.Items.ContainsKey(ApiAuth.AuthenticatedItem))
            {
                await next();
                return;
            }

            var state = context.RequestServices.GetRequiredService<AuthState>();
            var settings = context.RequestServices.GetRequiredService<AppSettings>();
            var auth = state.Current;
            var path = context.Request.Path;

            string? cookieMethod = null;
            if (!AuthGate.IsPublic(path) && auth.Mode is AuthMode.Local or AuthMode.Oidc)
            {
                var result = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                if (result.Succeeded)
                {
                    context.User = result.Principal!;
                    // Cookies from before auth modes existed have no method claim: they were local logins.
                    cookieMethod = result.Principal!.FindFirst(AuthClaims.Method)?.Value ?? AuthClaims.Local;
                }
            }
            var basicValid = auth.Mode == AuthMode.Basic && state.Basic.Verify(
                context.Request.Headers.Authorization.ToString(), settings.AuthUsername, settings.AuthPasswordHash, DateTimeOffset.UtcNow);

            switch (AuthGate.Decide(path, state.IsConfigured, auth, cookieMethod, basicValid))
            {
                case GateResult.RedirectSetup:
                    context.Response.Redirect("/setup");
                    return;
                case GateResult.RedirectLogin:
                    if (path.StartsWithSegments("/api")) context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    else context.Response.Redirect("/login");
                    return;
                case GateResult.BasicChallenge:
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "Basic realm=\"Kobracharmer\", charset=\"UTF-8\"";
                    return;
            }
            // Someone who is let in for the first time goes on in the setup guide.
            if (settings.SetupPending && state.IsConfigured && path == "/")
            {
                context.Response.Redirect("/wizard.html");
                return;
            }
            await next();
        });
    }

    private static Task SignInLocal(HttpContext ctx, string username)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, username), new Claim(AuthClaims.Method, AuthClaims.Local)],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }

    public static void MapKobraAuthEndpoints(this WebApplication app)
    {
        app.MapGet("/setup", (AuthState state, string? lang, AppSettings settings) =>
            state.IsConfigured ? Results.Redirect("/login") : Results.Content(Pages.Setup(state.Current, Languages.Known(lang ?? settings.Language)), "text/html"));

        app.MapPost("/setup", async (HttpContext ctx, AuthState state, AppSettings settings, IHttpClientFactory http) =>
        {
            if (state.IsConfigured) return Results.Redirect("/login");

            var form = await ctx.Request.ReadFormAsync();
            var language = Languages.Known(form["language"].ToString());
            var printerHost = form["printerHost"].ToString().Trim();
            var username = form["username"].ToString().Trim();
            var password = form["password"].ToString();
            var envMode = state.Current.FromEnvironment.Contains("Mode") || state.Current.ForcedLocal;
            var mode = envMode ? state.Current.Mode
                : Enum.TryParse<AuthMode>(form["authMode"].ToString(), ignoreCase: true, out var m) ? m : AuthMode.Local;

            IResult Error(string message) => Results.Content(Pages.Setup(state.Current, language, message), "text/html");

            if (string.IsNullOrEmpty(printerHost)) return Error("Enter the printer's IP address.");
            var hasCreds = !string.IsNullOrEmpty(username) && !string.IsNullOrEmpty(password);
            if (mode is AuthMode.Local or AuthMode.Basic && !hasCreds) return Error("Choose a username and password.");
            if (!string.IsNullOrEmpty(username) != !string.IsNullOrEmpty(password)) return Error("Fill in both username and password, or neither.");

            var candidate = Clone(settings.Auth);
            candidate.Mode = mode;
            if (mode == AuthMode.Oidc && !state.Current.FromEnvironment.Contains("Oidc:Authority"))
            {
                candidate.Oidc.Authority = form["oidcAuthority"].ToString().Trim();
                candidate.Oidc.ClientId = form["oidcClientId"].ToString().Trim();
                var secret = form["oidcClientSecret"].ToString();
                if (!string.IsNullOrEmpty(secret)) candidate.Oidc.ClientSecret = secret;
                candidate.Oidc.RequiredClaim = NullIfEmpty(form["oidcRequiredClaim"]);
                candidate.Oidc.DisplayName = NullIfEmpty(form["oidcDisplayName"]) ?? "SSO";
            }
            if (mode == AuthMode.Oidc && await CheckOidcAsync(candidate, app.Configuration, http) is { } oidcError) return Error(oidcError);

            var id = Guid.NewGuid().ToString("N");
            settings.Printers.Add(new PrinterProfile(id, "Printer 1", printerHost));
            settings.ActivePrinterId = id;
            if (hasCreds)
            {
                settings.AuthUsername = username;
                settings.AuthPasswordHash = PasswordHasher.Hash(password);
            }
            settings.Auth = candidate;
            settings.Language = language;
            settings.SetupPending = true;
            settings.Save();
            state.Changed();

            if (state.Current.Mode == AuthMode.Local && hasCreds)
            {
                await SignInLocal(ctx, username);
                return Results.Redirect("/");
            }
            return Results.Redirect(state.Current.Mode == AuthMode.Oidc ? "/login" : "/");
        });

        app.MapGet("/login", (AuthState state, string? error, string? signedout) =>
        {
            if (!state.IsConfigured) return Results.Redirect("/setup");
            if (state.Current.Mode is AuthMode.None or AuthMode.Basic) return Results.Redirect("/");
            return Results.Content(Pages.Login(state.Current, error, signedout != null ? "You are logged out." : null), "text/html");
        });

        app.MapPost("/login", async (HttpContext ctx, AuthState state, AppSettings settings) =>
        {
            if (!state.Current.LocalFormEnabled) return Results.Redirect("/login");
            var form = await ctx.Request.ReadFormAsync();
            var username = form["username"].ToString();
            var password = form["password"].ToString();

            if (!settings.HasLocalCredentials || username != settings.AuthUsername
                || !PasswordHasher.Verify(password, settings.AuthPasswordHash!))
            {
                return Results.Content(Pages.Login(state.Current, "Incorrect username or password."), "text/html");
            }

            await SignInLocal(ctx, username);
            return Results.Redirect("/");
        });

        app.MapGet("/login/oidc", (AuthState state) =>
            state.Current.Mode == AuthMode.Oidc && state.Current.OidcConfigured
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OidcScheme])
                : Results.Redirect("/login"));

        app.MapGet("/access-denied", (string? user) => Results.Content(Pages.AccessDenied(user), "text/html", statusCode: 403));

        app.MapPost("/logout", async (HttpContext ctx, AuthState state) =>
        {
            var viaOidc = ctx.User.FindFirst(AuthClaims.Method)?.Value == AuthClaims.Oidc;
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            // Also end the session at the provider, otherwise "log in" would silently log straight back in.
            if (viaOidc && state.Current.OidcConfigured)
                return Results.SignOut(new AuthenticationProperties { RedirectUri = "/login?signedout=1" }, [OidcScheme]);
            return Results.Redirect("/login?signedout=1");
        });

        app.MapPost("/api/setup/finish", (AppSettings settings) =>
        {
            if (settings.SetupPending)
            {
                settings.SetupPending = false;
                settings.Save();
            }
            return Results.Ok(new { ok = true });
        });

        // What the pages need to know: show a warning in "none" mode, and whether "Log out" makes sense.
        app.MapGet("/api/auth/info", (HttpContext ctx, AuthState state) => Results.Json(new
        {
            mode = state.Current.Mode.ToString().ToLowerInvariant(),
            user = ctx.User.Identity?.IsAuthenticated == true ? ctx.User.Identity.Name : null,
            canLogout = state.Current.Mode is AuthMode.Local or AuthMode.Oidc,
            forcedLocal = state.Current.ForcedLocal,
        }));

        app.MapGet("/api/settings/auth", (AuthState state, AppSettings settings) =>
        {
            var saved = settings.Auth;
            var eff = state.Current;
            return Results.Json(new
            {
                mode = eff.Mode.ToString().ToLowerInvariant(),
                savedMode = saved.Mode.ToString().ToLowerInvariant(),
                publicUrl = eff.PublicUrl,
                oidc = new
                {
                    authority = eff.Authority,
                    clientId = eff.ClientId,
                    hasClientSecret = !string.IsNullOrEmpty(eff.ClientSecret),
                    scopes = eff.Scopes,
                    requiredClaim = eff.RequiredClaimType == null ? null : eff.RequiredClaimType + "=" + eff.RequiredClaimValue,
                    displayName = eff.DisplayName,
                    allowLocalLogin = eff.AllowLocalLogin,
                    sessionHours = eff.SessionHours,
                },
                hasLocalCredentials = settings.HasLocalCredentials,
                localUsername = settings.AuthUsername,
                forcedLocal = eff.ForcedLocal,
                fromEnvironment = eff.FromEnvironment.Order().ToArray(),
            });
        });

        app.MapPut("/api/settings/auth", async (AuthSettingsRequest req, AuthState state, AppSettings settings, IHttpClientFactory http) =>
        {
            if (!Enum.TryParse<AuthMode>(req.Mode, ignoreCase: true, out var mode))
                return Results.BadRequest(new { error = "mode must be local, basic, oidc or none" });

            var candidate = Clone(settings.Auth);
            candidate.Mode = mode;
            candidate.PublicUrl = NullIfEmpty(req.PublicUrl);
            if (req.Oidc is { } o)
            {
                candidate.Oidc.Authority = NullIfEmpty(o.Authority);
                candidate.Oidc.ClientId = NullIfEmpty(o.ClientId);
                if (!string.IsNullOrEmpty(o.ClientSecret)) candidate.Oidc.ClientSecret = o.ClientSecret;
                if (!string.IsNullOrWhiteSpace(o.Scopes)) candidate.Oidc.Scopes = o.Scopes.Trim();
                candidate.Oidc.RequiredClaim = NullIfEmpty(o.RequiredClaim);
                if (candidate.Oidc.RequiredClaim != null && EffectiveAuth.ParseClaim(candidate.Oidc.RequiredClaim).Type == null)
                    return Results.BadRequest(new { error = "required claim must look like name=value, e.g. groups=kobra" });
                candidate.Oidc.DisplayName = NullIfEmpty(o.DisplayName) ?? "SSO";
                if (o.AllowLocalLogin is { } allow) candidate.Oidc.AllowLocalLogin = allow;
                if (o.SessionHours is > 0 and <= 24 * 90) candidate.Oidc.SessionHours = o.SessionHours.Value;
            }
            if (candidate.PublicUrl != null && !Uri.TryCreate(candidate.PublicUrl, UriKind.Absolute, out _))
                return Results.BadRequest(new { error = "public URL must be absolute, e.g. https://kobra.example.com" });

            var hasNewCreds = !string.IsNullOrWhiteSpace(req.Username) && !string.IsNullOrEmpty(req.Password);
            var effective = EffectiveAuth.Resolve(candidate, app.Configuration);
            if (effective.NeedsLocalCredentials && !settings.HasLocalCredentials && !hasNewCreds)
                return Results.BadRequest(new { error = "set a username and password for this mode" });
            if (effective.Mode == AuthMode.Oidc && await CheckOidcAsync(candidate, app.Configuration, http) is { } oidcError)
                return Results.BadRequest(new { error = oidcError });

            if (hasNewCreds)
            {
                settings.AuthUsername = req.Username!.Trim();
                settings.AuthPasswordHash = PasswordHasher.Hash(req.Password!);
            }
            settings.Auth = candidate;
            settings.Save();
            state.Changed();
            return Results.Ok(new { ok = true, mode = state.Current.Mode.ToString().ToLowerInvariant() });
        });
    }

    /// <summary>
    /// Fetches the provider's discovery document before OIDC is switched on, so a typo in the URL
    /// is caught here instead of locking everyone out. Returns an error message, or null if OK.
    /// </summary>
    private static async Task<string?> CheckOidcAsync(AuthSettings candidate, IConfiguration config, IHttpClientFactory http)
    {
        var eff = EffectiveAuth.Resolve(candidate, config);
        if (!eff.OidcConfigured) return "Fill in the issuer URL and client ID.";
        if (!Uri.TryCreate(eff.Authority, UriKind.Absolute, out var authority) || authority.Scheme is not ("http" or "https"))
            return "The issuer URL must start with http:// or https://.";
        var url = eff.Authority!.TrimEnd('/') + "/.well-known/openid-configuration";
        try
        {
            using var client = http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            using var res = await client.GetAsync(url);
            if (!res.IsSuccessStatusCode) return $"The provider answered {(int)res.StatusCode} for {url}. Check the issuer URL.";
            using var doc = System.Text.Json.JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            if (!doc.RootElement.TryGetProperty("authorization_endpoint", out _)) return $"{url} is not an OpenID Connect discovery document.";
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException)
        {
            return $"Could not reach {url}: {ex.Message}";
        }
    }

    private static AuthSettings Clone(AuthSettings s) => new()
    {
        Mode = s.Mode,
        PublicUrl = s.PublicUrl,
        Oidc = new OidcSettings
        {
            Authority = s.Oidc.Authority, ClientId = s.Oidc.ClientId, ClientSecret = s.Oidc.ClientSecret,
            Scopes = s.Oidc.Scopes, RequiredClaim = s.Oidc.RequiredClaim, DisplayName = s.Oidc.DisplayName,
            AllowLocalLogin = s.Oidc.AllowLocalLogin, SessionHours = s.Oidc.SessionHours,
        },
    };

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public record OidcSettingsRequest(string? Authority, string? ClientId, string? ClientSecret, string? Scopes,
    string? RequiredClaim, string? DisplayName, bool? AllowLocalLogin, int? SessionHours);
public record AuthSettingsRequest(string Mode, string? PublicUrl, OidcSettingsRequest? Oidc, string? Username, string? Password);
