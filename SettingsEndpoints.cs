namespace KobraLanMonitor;

/// <summary>Keys and integrations managed from the browser: slicer API key, API token, Home Assistant.</summary>
internal static class SettingsEndpoints
{
    internal static void MapSettingsEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        // --- Slicer API key (managed from the browser) ---

        app.MapGet("/api/settings/slicer-api-key", () =>
            Results.Json(new { configured = !string.IsNullOrEmpty(appSettings.SlicerApiKeyHash) }));

        // Generates (or replaces) the key. The plain key is returned only here, once.
        app.MapPost("/api/settings/slicer-api-key", () =>
        {
            var key = ApiKeys.Generate();
            appSettings.SlicerApiKeyHash = ApiKeys.Hash(key);
            appSettings.Save();
            return Results.Json(new { key });
        });

        app.MapDelete("/api/settings/slicer-api-key", () =>
        {
            appSettings.SlicerApiKeyHash = null;
            appSettings.Save();
            return Results.NoContent();
        });

        // --- Brand of the ACE filaments for OrcaSlicer's sync ---

        app.MapGet("/api/settings/orca-filament-brand", () => Results.Json(new { brand = appSettings.OrcaFilamentBrand }));

        app.MapPut("/api/settings/orca-filament-brand", (BrandRequest request) =>
        {
            if (request.Brand is not (Moonraker.Anycubic or Moonraker.Generic))
                return Results.BadRequest(new { error = "brand must be anycubic or generic" });
            appSettings.OrcaFilamentBrand = request.Brand;
            appSettings.Save();
            return Results.Json(new { brand = appSettings.OrcaFilamentBrand });
        });

        // --- API token for home automation (Home Assistant etc.), managed from the browser ---

        app.MapGet("/api/settings/api-token", () =>
            Results.Json(new { configured = !string.IsNullOrEmpty(appSettings.ApiTokenHash) }));

        app.MapPost("/api/settings/api-token", () =>
        {
            var token = ApiKeys.Generate();
            appSettings.ApiTokenHash = ApiKeys.Hash(token);
            appSettings.Save();
            return Results.Json(new { token });
        });

        app.MapDelete("/api/settings/api-token", () =>
        {
            appSettings.ApiTokenHash = null;
            appSettings.Save();
            return Results.NoContent();
        });

        ApiV1.Map(app);

        // --- Home Assistant over MQTT Discovery (the user's own broker) ---

        app.MapGet("/api/settings/home-assistant", (HomeAssistantMqttService ha) =>
        {
            var (s, env) = ha.Effective();
            var status = ha.Status;
            return Results.Json(new
            {
                enabled = s.Enabled, host = s.Host, port = s.Port, username = s.Username,
                hasPassword = !string.IsNullOrEmpty(s.Password), useTls = s.UseTls,
                discoveryPrefix = s.DiscoveryPrefix, baseTopic = s.BaseTopic,
                fromEnvironment = env.Order().ToArray(),
                status = new { connected = status.Connected, lastError = status.LastError, lastErrorAt = status.LastErrorAt, connectedSince = status.ConnectedSince },
            });
        });

        app.MapPut("/api/settings/home-assistant", (HomeAssistantRequest req, HomeAssistantMqttService ha) =>
        {
            if (req.Enabled && string.IsNullOrWhiteSpace(req.Host)) return Results.BadRequest(new { error = "set the broker host" });
            if (req.Port is < 1 or > 65535) return Results.BadRequest(new { error = "port must be 1-65535" });
            static bool ValidTopic(string? t) => !string.IsNullOrWhiteSpace(t) && !t.Contains('#') && !t.Contains('+') && !t.StartsWith('/') && !t.EndsWith('/');
            if (!ValidTopic(req.DiscoveryPrefix) || !ValidTopic(req.BaseTopic))
                return Results.BadRequest(new { error = "topics may not be empty, contain # or +, or start/end with /" });

            var s = appSettings.HomeAssistant;
            s.Enabled = req.Enabled;
            s.Host = req.Host?.Trim();
            s.Port = req.Port;
            s.Username = string.IsNullOrWhiteSpace(req.Username) ? null : req.Username.Trim();
            if (req.ClearPassword) s.Password = null;
            else if (!string.IsNullOrEmpty(req.Password)) s.Password = req.Password;
            s.UseTls = req.UseTls;
            s.DiscoveryPrefix = req.DiscoveryPrefix!.Trim();
            s.BaseTopic = req.BaseTopic!.Trim();
            appSettings.Save();
            ha.Restart();
            return Results.Ok(new { ok = true });
        });
    }
}

internal sealed record BrandRequest(string? Brand);
