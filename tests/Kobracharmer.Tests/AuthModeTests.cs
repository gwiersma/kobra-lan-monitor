using System.Security.Claims;
using System.Text;
using Kobracharmer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Kobracharmer.Tests;

public class EffectiveAuthTests
{
    private static IConfiguration Env(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => KeyValuePair.Create(v.Key, (string?)v.Value))).Build();

    [Fact]
    public void Defaults_to_local_for_existing_installs()
    {
        var auth = EffectiveAuth.Resolve(new AuthSettings(), Env());
        Assert.Equal(AuthMode.Local, auth.Mode);
        Assert.True(auth.LocalFormEnabled);
        Assert.Empty(auth.FromEnvironment);
    }

    [Fact]
    public void Environment_overrides_saved_settings_field_by_field()
    {
        var saved = new AuthSettings { Mode = AuthMode.Local, Oidc = { Authority = "https://saved", ClientId = "saved-id", ClientSecret = "saved" } };
        var auth = EffectiveAuth.Resolve(saved, Env(("Auth:Mode", "OIDC"), ("Auth:Oidc:ClientSecret", "from-secret"), ("Auth:PublicUrl", "https://kobra.example.com/")));

        Assert.Equal(AuthMode.Oidc, auth.Mode);
        Assert.Equal("https://saved", auth.Authority);
        Assert.Equal("from-secret", auth.ClientSecret);
        Assert.Equal("https://kobra.example.com", auth.PublicUrl);
        Assert.Equal(new[] { "Mode", "Oidc:ClientSecret", "PublicUrl" }, auth.FromEnvironment.Order());
    }

    [Fact]
    public void Invalid_mode_in_environment_is_ignored()
    {
        var auth = EffectiveAuth.Resolve(new AuthSettings { Mode = AuthMode.Basic }, Env(("Auth:Mode", "everyone")));
        Assert.Equal(AuthMode.Basic, auth.Mode);
        Assert.DoesNotContain("Mode", auth.FromEnvironment);
    }

    [Fact]
    public void ForceLocal_is_the_recovery_path()
    {
        var saved = new AuthSettings { Mode = AuthMode.Oidc, Oidc = { Authority = "https://idp", ClientId = "c", AllowLocalLogin = false } };
        var auth = EffectiveAuth.Resolve(saved, Env(("Auth:ForceLocal", "true")));
        Assert.Equal(AuthMode.Local, auth.Mode);
        Assert.True(auth.ForcedLocal);
        Assert.True(auth.LocalFormEnabled);
    }

    [Fact]
    public void Local_form_can_be_disabled_once_oidc_is_configured()
    {
        var oidc = new AuthSettings { Mode = AuthMode.Oidc, Oidc = { Authority = "https://idp", ClientId = "c", AllowLocalLogin = false } };
        Assert.False(EffectiveAuth.Resolve(oidc, Env()).LocalFormEnabled);

        // ...but not while OIDC is incomplete, or nobody could log in.
        var incomplete = new AuthSettings { Mode = AuthMode.Oidc, Oidc = { AllowLocalLogin = false } };
        Assert.True(EffectiveAuth.Resolve(incomplete, Env()).LocalFormEnabled);
    }

    [Theory]
    [InlineData("groups=kobra", "groups", "kobra")]
    [InlineData(" roles = printer-admin ", "roles", "printer-admin")]
    [InlineData("email=a=b", "email", "a=b")]
    [InlineData("groups", null, null)]
    [InlineData("=x", null, null)]
    [InlineData("x=", null, null)]
    [InlineData("", null, null)]
    public void Parses_required_claim(string text, string? type, string? value) =>
        Assert.Equal((type, value), EffectiveAuth.ParseClaim(text));

    private static EffectiveAuth WithClaim(string claim) =>
        EffectiveAuth.Resolve(new AuthSettings { Mode = AuthMode.Oidc, Oidc = { RequiredClaim = claim } }, Env());

    private static ClaimsPrincipal User(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "test"));

    [Fact]
    public void Required_claim_matches_one_of_several_group_claims() =>
        Assert.True(WithClaim("groups=kobra").HasRequiredClaim(User(("groups", "admins"), ("groups", "kobra"))));

    [Fact]
    public void Required_claim_matches_inside_a_json_array_claim() =>
        Assert.True(WithClaim("groups=kobra").HasRequiredClaim(User(("groups", "[\"admins\",\"kobra\"]"))));

    [Fact]
    public void Missing_required_claim_is_refused()
    {
        Assert.False(WithClaim("groups=kobra").HasRequiredClaim(User(("groups", "admins"))));
        Assert.False(WithClaim("groups=kobra").HasRequiredClaim(User(("roles", "kobra"))));
        Assert.False(WithClaim("groups=kobra").HasRequiredClaim(User(("groups", "kobra-old"))));
    }

    [Fact]
    public void No_required_claim_lets_everyone_from_the_provider_in() =>
        Assert.True(EffectiveAuth.Resolve(new AuthSettings(), Env()).HasRequiredClaim(User()));
}

public class AuthGateTests
{
    private static EffectiveAuth Mode(AuthMode mode, bool allowLocal = true) => EffectiveAuth.Resolve(
        new AuthSettings { Mode = mode, Oidc = { Authority = "https://idp", ClientId = "c", AllowLocalLogin = allowLocal } },
        new ConfigurationBuilder().Build());

    private static GateResult Decide(string path, AuthMode mode, string? cookie = null, bool basic = false, bool configured = true, bool allowLocal = true) =>
        AuthGate.Decide(new PathString(path), configured, Mode(mode, allowLocal), cookie, basic);

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/login")]
    [InlineData("/setup")]
    [InlineData("/signin-oidc")]
    [InlineData("/signout-callback-oidc")]
    [InlineData("/access-denied")]
    [InlineData("/favicon.png")]
    public void Public_paths_are_always_reachable(string path)
    {
        foreach (var mode in Enum.GetValues<AuthMode>()) Assert.Equal(GateResult.Allow, Decide(path, mode));
    }

    [Fact]
    public void Unconfigured_app_sends_everything_else_to_setup()
    {
        Assert.Equal(GateResult.RedirectSetup, Decide("/", AuthMode.Local, configured: false));
        Assert.Equal(GateResult.RedirectSetup, Decide("/", AuthMode.None, configured: false));
        Assert.Equal(GateResult.Allow, Decide("/setup", AuthMode.Local, configured: false));
    }

    [Fact]
    public void Local_needs_a_local_session_cookie()
    {
        Assert.Equal(GateResult.RedirectLogin, Decide("/", AuthMode.Local));
        Assert.Equal(GateResult.Allow, Decide("/", AuthMode.Local, cookie: AuthClaims.Local));
        // An OIDC session from before switching back to local doesn't count.
        Assert.Equal(GateResult.RedirectLogin, Decide("/", AuthMode.Local, cookie: AuthClaims.Oidc));
    }

    [Fact]
    public void Oidc_accepts_oidc_sessions_and_local_ones_only_while_local_login_is_allowed()
    {
        Assert.Equal(GateResult.Allow, Decide("/api/queue", AuthMode.Oidc, cookie: AuthClaims.Oidc));
        Assert.Equal(GateResult.Allow, Decide("/", AuthMode.Oidc, cookie: AuthClaims.Local, allowLocal: true));
        Assert.Equal(GateResult.RedirectLogin, Decide("/", AuthMode.Oidc, cookie: AuthClaims.Local, allowLocal: false));
        Assert.Equal(GateResult.RedirectLogin, Decide("/", AuthMode.Oidc));
    }

    [Fact]
    public void Basic_challenges_without_valid_credentials()
    {
        Assert.Equal(GateResult.BasicChallenge, Decide("/", AuthMode.Basic));
        Assert.Equal(GateResult.BasicChallenge, Decide("/", AuthMode.Basic, cookie: AuthClaims.Local));
        Assert.Equal(GateResult.Allow, Decide("/", AuthMode.Basic, basic: true));
    }

    [Fact]
    public void None_lets_everything_through() =>
        Assert.Equal(GateResult.Allow, Decide("/api/print/stop", AuthMode.None));
}

public class BasicAuthVerifierTests
{
    private static readonly string Hash = PasswordHasher.Hash("secret");
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static string Header(string user, string pass) => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + pass));

    [Fact]
    public void Accepts_the_local_credentials() =>
        Assert.True(new BasicAuthVerifier().Verify(Header("gerben", "secret"), "gerben", Hash, Now));

    [Theory]
    [InlineData("gerben", "wrong")]
    [InlineData("other", "secret")]
    public void Rejects_wrong_credentials(string user, string pass) =>
        Assert.False(new BasicAuthVerifier().Verify(Header(user, pass), "gerben", Hash, Now));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Bearer abc")]
    [InlineData("Basic !!!notbase64")]
    [InlineData("Basic Z2VyYmVu")] // "gerben", no colon
    public void Rejects_malformed_headers(string? header) =>
        Assert.False(new BasicAuthVerifier().Verify(header, "gerben", Hash, Now));

    [Fact]
    public void Rejects_when_no_local_credentials_exist() =>
        Assert.False(new BasicAuthVerifier().Verify(Header("gerben", "secret"), null, null, Now));

    [Fact]
    public void Cached_success_does_not_survive_a_password_change()
    {
        var v = new BasicAuthVerifier();
        Assert.True(v.Verify(Header("gerben", "secret"), "gerben", Hash, Now));
        Assert.False(v.Verify(Header("gerben", "secret"), "gerben", PasswordHasher.Hash("new"), Now));
    }
}
