namespace Kobracharmer;

/// <summary>Printer profiles (add, edit, remove, activate), camera settings and the live status.</summary>
internal static class PrinterEndpoints
{
    internal static void MapPrinterEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        // Multi-printer support (14/09/2026): most people have exactly one Anycubic printer, but plenty
        // have more (an ACE-equipped machine alongside an older one, or just more than one on the same
        // network). Only one printer is ever actively monitored at a time -- switching tears down the old
        // MQTT connection and brings up a new one, rather than juggling several live sessions at once.
        // NetworkCameraPassword is included here (not just on the active printer) so the edit form can
        // be pre-filled without a "blank the password by editing anything else" footgun -- this app is
        // self-hosted/local-only, same trust boundary as Kobra Time Lapse storing its own camera
        // password in plaintext settings.json, not a public multi-tenant service.
        app.MapGet("/api/printers", (PrinterState state) => Results.Json(
            appSettings.Printers.Select(p => new
            {
                p.Id, p.Name, p.Host, p.NetworkCameraHost, p.NetworkCameraUsername, p.NetworkCameraPassword, p.NetworkCameraRtspPath,
                p.HasNetworkCamera, p.EffectiveCameraSource, p.CameraRotationDeg,
                active = p.Id == appSettings.ActivePrinterId,
                // The model the printer itself reports in /info (#84), once connected.
                model = p.Id == appSettings.ActivePrinterId && state.SlicerPrinterModel is { } m && m.Host == p.Host ? m.Name : null,
            })));

        // Does a printer answer here, and is it one this app can talk to? For the setup guide; saves nothing.
        app.MapPost("/api/printers/test", async (TestPrinterRequest req, CancellationToken ct) =>
        {
            var (model, error) = await LanCredentialDiscovery.TestAsync(req.Host?.Trim(), ct);
            return error == null ? Results.Json(new { model }) : Results.BadRequest(new { error });
        });

        app.MapPost("/api/printers", (AddPrinterRequest req) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Host))
                return Results.BadRequest(new { error = "name and host are required" });

            var profile = new PrinterProfile(Guid.NewGuid().ToString("N"), req.Name.Trim(), req.Host.Trim())
            {
                NetworkCameraHost = string.IsNullOrWhiteSpace(req.NetworkCameraHost) ? null : req.NetworkCameraHost.Trim(),
                NetworkCameraUsername = req.NetworkCameraUsername?.Trim(),
                NetworkCameraPassword = req.NetworkCameraPassword,
                NetworkCameraRtspPath = string.IsNullOrWhiteSpace(req.NetworkCameraRtspPath) ? "/Streaming/Channels/101/" : req.NetworkCameraRtspPath.Trim(),
            };
            appSettings.Printers.Add(profile);

            // The very first printer ever added (e.g. via /setup) is activated automatically; later
            // additions are just saved -- switching to one is a separate, deliberate action.
            if (appSettings.ActivePrinterId == null)
            {
                appSettings.ActivePrinterId = profile.Id;
            }
            appSettings.Save();
            return Results.Json(profile);
        });

        app.MapPut("/api/printers/{id}", (string id, AddPrinterRequest req, PrinterState state, MqttMonitorService mqtt) =>
        {
            var index = appSettings.Printers.FindIndex(p => p.Id == id);
            if (index == -1) return Results.NotFound(new { error = "No such printer." });
            if (string.IsNullOrWhiteSpace(req.Name) || string.IsNullOrWhiteSpace(req.Host))
                return Results.BadRequest(new { error = "name and host are required" });

            var existing = appSettings.Printers[index];
            var wasActive = existing.Id == appSettings.ActivePrinterId;
            var hostChanged = existing.Host != req.Host.Trim();

            // A camera-source override only makes sense while a network camera is actually configured --
            // clearing the network camera (host now blank) drops any override too, back to onboard.
            var newNetworkHost = string.IsNullOrWhiteSpace(req.NetworkCameraHost) ? null : req.NetworkCameraHost.Trim();
            appSettings.Printers[index] = existing with
            {
                Name = req.Name.Trim(),
                Host = req.Host.Trim(),
                NetworkCameraHost = newNetworkHost,
                NetworkCameraUsername = req.NetworkCameraUsername?.Trim(),
                NetworkCameraPassword = req.NetworkCameraPassword,
                NetworkCameraRtspPath = string.IsNullOrWhiteSpace(req.NetworkCameraRtspPath) ? "/Streaming/Channels/101/" : req.NetworkCameraRtspPath.Trim(),
                CameraSourceOverride = newNetworkHost == null ? null : existing.CameraSourceOverride,
            };
            appSettings.Save();

            if (wasActive && hostChanged)
            {
                state.Reset();
                mqtt.NotifyPrinterSwitched();
            }
            return Results.Json(appSettings.Printers[index]);
        });

        app.MapPost("/api/camera/source", (CameraSourceRequest req) =>
        {
            var printer = appSettings.ActivePrinter;
            if (printer == null) return Results.NotFound(new { error = "No active printer." });
            if (req.Source != "network" && req.Source != "onboard")
                return Results.BadRequest(new { error = "source must be 'network' or 'onboard'" });
            if (req.Source == "network" && !printer.HasNetworkCamera)
                return Results.BadRequest(new { error = "No network camera configured for this printer." });

            var index = appSettings.Printers.FindIndex(p => p.Id == printer.Id);
            appSettings.Printers[index] = printer with { CameraSourceOverride = req.Source };
            appSettings.Save();
            return Results.Ok(new { ok = true, source = req.Source });
        });

        app.MapPost("/api/camera/rotation", (CameraRotationRequest req) =>
        {
            var printer = appSettings.ActivePrinter;
            if (printer == null) return Results.NotFound(new { error = "No active printer." });
            if (req.RotationDeg != 0 && req.RotationDeg != 90 && req.RotationDeg != 180 && req.RotationDeg != 270)
                return Results.BadRequest(new { error = "rotationDeg must be 0, 90, 180 or 270" });

            var index = appSettings.Printers.FindIndex(p => p.Id == printer.Id);
            appSettings.Printers[index] = printer with { CameraRotationDeg = req.RotationDeg };
            appSettings.Save();
            return Results.Ok(new { ok = true, rotationDeg = req.RotationDeg });
        });

        app.MapDelete("/api/printers/{id}", (string id, PrinterState state, MqttMonitorService mqtt, PrintStatisticsService statistics) =>
        {
            if (appSettings.Printers.Count <= 1)
                return Results.BadRequest(new { error = "Can't remove your only printer -- add another first." });

            var removed = appSettings.Printers.RemoveAll(p => p.Id == id) > 0;
            if (!removed) return Results.NotFound(new { error = "No such printer." });
            statistics.Forget(id);

            if (appSettings.ActivePrinterId == id)
            {
                appSettings.ActivePrinterId = appSettings.Printers[0].Id;
                state.Reset();
                mqtt.NotifyPrinterSwitched();
            }
            appSettings.Save();
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/printers/{id}/activate", (string id, PrinterState state, MqttMonitorService mqtt) =>
        {
            if (appSettings.Printers.All(p => p.Id != id)) return Results.NotFound(new { error = "No such printer." });
            if (appSettings.ActivePrinterId == id) return Results.Ok(new { ok = true }); // already active, nothing to do

            appSettings.ActivePrinterId = id;
            appSettings.Save();
            state.Reset();
            mqtt.NotifyPrinterSwitched();
            return Results.Ok(new { ok = true });
        });

        app.MapGet("/api/status", (PrinterState state) => Results.Json(state.Snapshot()));
    }
}
