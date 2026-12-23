using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Kobracharmer;

/// <summary>How people log in to the web UI. Machine access (slicer key, API token) is separate
/// and works the same in every mode, see <see cref="ApiAuth"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AuthMode>))]
public enum AuthMode
{
    /// <summary>Login form with the local username/password (the default).</summary>
    Local,
    /// <summary>HTTP Basic auth with the local username/password: the browser asks, curl works.</summary>
    Basic,
    /// <summary>OpenID Connect (Authentik, Keycloak, Authelia, Zitadel, Google…).</summary>
    Oidc,
    /// <summary>No login at all: for a trusted LAN or behind a proxy that does its own auth.</summary>
    None,
}

/// <summary>Auth settings as saved in settings.json (set from the UI).</summary>
public class AuthSettings
{
    public AuthMode Mode { get; set; } = AuthMode.Local;
    /// <summary>External base URL (e.g. https://kobra.example.com) when behind a reverse proxy.</summary>
    public string? PublicUrl { get; set; }
    public OidcSettings Oidc { get; set; } = new();
}

public class OidcSettings
{
    public string? Authority { get; set; }
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string Scopes { get; set; } = "openid profile email";
    /// <summary>Optional "claim=value", e.g. "groups=kobra". Users without it get "no access".</summary>
    public string? RequiredClaim { get; set; }
    /// <summary>Text on the login button: "Log in with {DisplayName}".</summary>
    public string DisplayName { get; set; } = "SSO";
    /// <summary>Whether the local username/password form still works next to OIDC.</summary>
    public bool AllowLocalLogin { get; set; } = true;
    public int SessionHours { get; set; } = 12;
}

/// <summary>
/// The auth configuration in effect: the saved settings with environment variables on top
/// (Auth__Mode, Auth__PublicUrl, Auth__Oidc__ClientSecret, …), so Docker/Helm can configure
/// everything (including secrets) without the UI. Auth__ForceLocal=true is the recovery path when
/// OIDC is broken: it forces the local login form, whatever the settings say.
/// </summary>
public record EffectiveAuth(
    AuthMode Mode,
    string? PublicUrl,
    string? Authority,
    string? ClientId,
    string? ClientSecret,
    string Scopes,
    string? RequiredClaimType,
    string? RequiredClaimValue,
    string DisplayName,
    bool AllowLocalLogin,
    int SessionHours,
    bool ForcedLocal,
    IReadOnlySet<string> FromEnvironment)
{
    public bool OidcConfigured => !string.IsNullOrWhiteSpace(Authority) && !string.IsNullOrWhiteSpace(ClientId);

    /// <summary>Whether the username/password form may be used in this mode.</summary>
    public bool LocalFormEnabled => Mode == AuthMode.Local || (Mode == AuthMode.Oidc && (AllowLocalLogin || !OidcConfigured));

    /// <summary>Whether a local username/password must exist for this mode to be usable.</summary>
    public bool NeedsLocalCredentials => Mode is AuthMode.Local or AuthMode.Basic;

    public static EffectiveAuth Resolve(AuthSettings saved, IConfiguration config)
    {
        var env = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Str(string key, string? fallback)
        {
            var v = config[$"Auth:{key}"];
            if (string.IsNullOrWhiteSpace(v)) return fallback;
            env.Add(key);
            return v.Trim();
        }

        var modeText = Str("Mode", null);
        var mode = modeText != null && Enum.TryParse<AuthMode>(modeText, ignoreCase: true, out var m) ? m : saved.Mode;
        if (modeText != null && !Enum.TryParse<AuthMode>(modeText, ignoreCase: true, out _)) env.Remove("Mode");

        var forceLocal = bool.TryParse(config["Auth:ForceLocal"], out var f) && f;
        if (forceLocal) mode = AuthMode.Local;

        var allowLocalText = Str("Oidc:AllowLocalLogin", null);
        var allowLocal = allowLocalText != null && bool.TryParse(allowLocalText, out var al) ? al : saved.Oidc.AllowLocalLogin;
        var hoursText = Str("Oidc:SessionHours", null);
        var hours = hoursText != null && int.TryParse(hoursText, out var h) && h > 0 ? h : Math.Max(1, saved.Oidc.SessionHours);

        var (claimType, claimValue) = ParseClaim(Str("Oidc:RequiredClaim", saved.Oidc.RequiredClaim));

        return new EffectiveAuth(
            mode,
            Str("PublicUrl", saved.PublicUrl)?.TrimEnd('/'),
            Str("Oidc:Authority", saved.Oidc.Authority),
            Str("Oidc:ClientId", saved.Oidc.ClientId),
            Str("Oidc:ClientSecret", saved.Oidc.ClientSecret),
            Str("Oidc:Scopes", saved.Oidc.Scopes) ?? "openid profile email",
            claimType, claimValue,
            Str("Oidc:DisplayName", saved.Oidc.DisplayName) ?? "SSO",
            allowLocal, hours, forceLocal, env);
    }

    public static (string? Type, string? Value) ParseClaim(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        var eq = text.IndexOf('=');
        if (eq <= 0 || eq == text.Length - 1) return (null, null);
        return (text[..eq].Trim(), text[(eq + 1)..].Trim());
    }

    /// <summary>
    /// Whether the user has the required claim. Group claims arrive in many shapes (one claim per
    /// group, or one JSON array claim), so every claim of that type is checked, and JSON arrays
    /// are split.
    /// </summary>
    public bool HasRequiredClaim(ClaimsPrincipal user)
    {
        if (RequiredClaimType == null) return true;
        foreach (var claim in user.FindAll(RequiredClaimType))
        {
            var v = claim.Value.Trim();
            if (v == RequiredClaimValue) return true;
            if (v.StartsWith('['))
            {
                try
                {
                    var items = System.Text.Json.JsonSerializer.Deserialize<string[]>(v);
                    if (items != null && items.Contains(RequiredClaimValue)) return true;
                }
                catch (System.Text.Json.JsonException) { }
            }
        }
        return false;
    }
}

/// <summary>Claim on the session cookie saying how the user logged in.</summary>
public static class AuthClaims
{
    public const string Method = "kobra_auth_method";
    public const string Local = "local";
    public const string Oidc = "oidc";
}

public enum GateResult { Allow, RedirectSetup, RedirectLogin, BasicChallenge }

/// <summary>The access rule for a browser request, given the mode and what the request carries.</summary>
public static class AuthGate
{
    /// <summary>Paths that are reachable without any login.</summary>
    public static bool IsPublic(PathString path) =>
        path.StartsWithSegments("/setup") || path.StartsWithSegments("/login")
        || path.StartsWithSegments("/healthz") || path.StartsWithSegments("/signin-oidc")
        || path.StartsWithSegments("/language.js")   // the texts of the login page
        || path.StartsWithSegments("/favicon.png")
        || path.StartsWithSegments("/signout-callback-oidc") || path.StartsWithSegments("/access-denied");

    /// <param name="cookieMethod">The <see cref="AuthClaims.Method"/> of a valid session cookie, or null.</param>
    /// <param name="basicValid">Whether the request carries valid HTTP Basic credentials.</param>
    public static GateResult Decide(PathString path, bool configured, EffectiveAuth auth, string? cookieMethod, bool basicValid)
    {
        if (!configured) return IsPublic(path) ? GateResult.Allow : GateResult.RedirectSetup;
        if (IsPublic(path)) return GateResult.Allow;

        return auth.Mode switch
        {
            AuthMode.None => GateResult.Allow,
            AuthMode.Basic => basicValid ? GateResult.Allow : GateResult.BasicChallenge,
            AuthMode.Local => cookieMethod == AuthClaims.Local ? GateResult.Allow : GateResult.RedirectLogin,
            AuthMode.Oidc => cookieMethod == AuthClaims.Oidc || (cookieMethod == AuthClaims.Local && auth.LocalFormEnabled)
                ? GateResult.Allow
                : GateResult.RedirectLogin,
            _ => GateResult.RedirectLogin,
        };
    }
}

/// <summary>
/// HTTP Basic auth against the local username/password. A browser sends the header on every
/// request (every image, every poll), and PBKDF2 is slow on purpose, so a successful check is
/// remembered for a few minutes by a hash of the header (never the password itself).
/// </summary>
public class BasicAuthVerifier
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _verified = new();

    public bool Verify(string? authorizationHeader, string? username, string? passwordHash, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(authorizationHeader) || username == null || passwordHash == null) return false;
        if (!authorizationHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;

        // The cache key includes the stored hash, so changing the password invalidates it.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(passwordHash + "\n" + authorizationHeader)));
        if (_verified.TryGetValue(key, out var until) && until > now) return true;

        string decoded;
        try
        {
            decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorizationHeader["Basic ".Length..].Trim()));
        }
        catch (FormatException)
        {
            return false;
        }
        var colon = decoded.IndexOf(':');
        if (colon < 0) return false;
        if (decoded[..colon] != username || !PasswordHasher.Verify(decoded[(colon + 1)..], passwordHash)) return false;

        if (_verified.Count > 1000) _verified.Clear();
        _verified[key] = now + CacheFor;
        return true;
    }
}
