using System.Text.Json;

namespace KobraLanMonitor;

/// <summary>Talking to the active printer: camera stream, print start/stop and settings, files, firmware,
/// light, ACE drying and the advanced commands.</summary>
internal static class PrinterControlEndpoints
{
    internal static void MapPrinterControlEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        app.MapGet("/api/stream.mjpg", (HttpContext ctx, MqttMonitorService mqtt, ILoggerFactory lf) =>
            CameraStreamHandler.StreamAsync(ctx, appSettings, app.Configuration, mqtt, lf.CreateLogger("CameraStream")));

        app.MapPost("/api/camera/stop", async (MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var sent = await mqtt.SendVideoCaptureControlAsync(false, ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        // Pause/resume for the dashboard (#88); the same commands as /api/v1 and Home Assistant.
        app.MapPost("/api/print/pause", async (MqttMonitorService mqtt, CancellationToken ct) =>
            await mqtt.SendPrintCommandAsync("pause", ct)
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));
        app.MapPost("/api/print/resume", async (MqttMonitorService mqtt, CancellationToken ct) =>
            await mqtt.SendPrintCommandAsync("resume", ct)
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        app.MapPost("/api/print/stop", async (MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var sent = await mqtt.SendPrintCommandAsync("stop", ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPost("/api/print/move", async (AxisMoveRequest req, MqttMonitorService mqtt, PrinterState state) =>
        {
            var axis = req.Axis switch
            {
                "x" => 1,
                "y" => 2,
                "z" => 3,
                "xy" when req.DistanceMm is null => 4,
                "all" when req.DistanceMm is null => 5, // X and Y, then Z
                _ => 0,
            };
            if (string.IsNullOrEmpty(req.PrinterId) || axis == 0 ||
                req.DistanceMm is not (null or -10 or -5 or -1 or 1 or 5 or 10))
                return Results.BadRequest(new { error = "Choose a printer, a valid axis and a supported step size." });

            if (req.PrinterId != appSettings.ActivePrinterId)
                return Results.Conflict(new { error = "The active printer changed. Refresh the dashboard." });
            if (!state.CanMove)
                return Results.Conflict(new { error = "Movement requires a connected, idle printer." });
            if (!mqtt.MotionLock.Wait(0))
                return Results.Conflict(new { error = "Wait for the current movement to finish (or the camera calibration)." });

            try
            {
                var moveType = req.DistanceMm switch { null => 2, < 0 => 0, _ => 1 };
                var reply = axis == 5
                    ? await mqtt.SendHomeAllAsync(req.PrinterId)
                    : await mqtt.SendAxisMoveAsync(req.PrinterId, axis, moveType, Math.Abs(req.DistanceMm ?? 0));
                if (reply == null)
                    return Results.Json(new { error = "No movement confirmation. Check the printer before trying again." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                if (!MqttMonitorService.MoveSucceeded(reply))
                    return Results.Conflict(new { error = req.DistanceMm == null
                        ? "The printer declined homing."
                        : "The printer declined the move. Check homing and the travel limits." });

                return Results.Ok(new { ok = true });
            }
            finally
            {
                mqtt.MotionLock.Release();
            }
        });

        app.MapGet("/api/files", async (string target, string? path, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var action = target switch
            {
                "local" => "listLocal",
                "usb" => "listUdisk",
                // Confirmed real wire command (13/09/2026, found as a literal "file:listVideo" string in
                // gkapi's own binary) -- same "file" type family as listLocal/listUdisk above, so treated
                // with the same confidence. Lists time-lapse video output specifically.
                "video" => "listVideo",
                _ => null,
            };
            if (action == null) return Results.BadRequest(new { error = "target must be 'local', 'usb', or 'video'" });

            var response = await mqtt.SendFileCommandAsync(action, new { path = string.IsNullOrEmpty(path) ? "/" : path }, ct);
            if (response == null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var files = FileListParser.Parse(response.Value);
            return Results.Json(files);
        });

        // NOT an active query -- confirmed 13/09/2026 (via Rinkhals' own working check_updates.py) that no
        // such command exists on this firmware: gkapi auto-publishes reportVersion on every cloud connect,
        // and the server's real answer (if any) arrives asynchronously on a plain "ota" topic that
        // PrinterState.ApplyMessage already captures passively whenever it's overheard. So "checking" here
        // just means "report whatever's already been seen" -- there is nothing this endpoint can do to force
        // a fresh answer. Still requires the printer's own cloud connection to be up at all (LAN mode alone
        // does not provide that), so an empty result is expected and correct, not a bug, until the real
        // device.ini/cloud certs are in place (see the k3m-firmware-emulator project).
        app.MapPost("/api/firmware/check", (PrinterState state) =>
        {
            var result = new
            {
                printer = new { currentVersion = state.PrinterVersion },
                acePro = new { currentVersion = state.AceProVersion },
                latestOtaData = state.LatestOtaData,
                latestOtaAt = state.LatestOtaAt,
                checkedAt = DateTimeOffset.UtcNow,
            };

            // Saved locally so the popup can show "last checked" without re-deriving this every open --
            // "nothing overheard yet" is itself a real, informative result worth remembering.
            appSettings.LastFirmwareCheckJson = JsonSerializer.Serialize(result);
            appSettings.LastFirmwareCheckAt = result.checkedAt;
            appSettings.Save();

            return Results.Json(result);
        });

        // Whatever the last check-for-updates result was, without triggering a new (possibly slow,
        // possibly cloud-dependent) query -- lets the popup show something useful the instant it opens.
        app.MapGet("/api/firmware/last", () =>
        {
            if (appSettings.LastFirmwareCheckJson == null) return Results.Json(new { checkedAt = (DateTimeOffset?)null });
            using var doc = JsonDocument.Parse(appSettings.LastFirmwareCheckJson);
            return Results.Text(doc.RootElement.GetRawText(), "application/json");
        });

        // Cloud-free update check (13/09/2026): compares the printer's real current version (already
        // known locally via the LAN "info" report, see PrinterState.PrinterVersion) against the latest
        // version listed in Data/firmware-manifest.json -- no Anycubic cloud account, device pairing, or
        // authenticated download API involved anywhere in this path. This is genuinely what the whole
        // cert/cloud investigation was trying to route around; this sidesteps it entirely.
        //
        // This is now OUR OWN maintained copy (Jason's explicit call, 13/09/2026), not a live third-party
        // fetch -- see the manifest file's own "note" field for full provenance. It was seeded from
        // jbatonnet/Rinkhals.Firmwares (a real, checksummed, actively-maintained community mirror --
        // confirmed via their own build tooling, build/prepare-version.sh, which uses this exact source
        // to fetch official firmware for their patch-building process). Worth being upfront about
        // provenance regardless of who hosts the copy: this traces back to a community mirror, not
        // Anycubic's own server -- Anycubic doesn't publish a public direct-download page for this model
        // at all (checked wiki.anycubic.com directly; the firmware-upgrade-log page lists version history
        // with no download links, and the firmware-software page doesn't list the Kobra 3 Max at all).
        // Keeping this as our own file (rather than a live fetch) means adding other printer models later
        // only requires editing our own JSON, not depending on Rinkhals tracking a model we care about.
        app.MapGet("/api/firmware/public-latest", (string? model) =>
        {
            var modelCode = string.IsNullOrWhiteSpace(model) ? "K3M" : model;
            try
            {
                var manifestPath = Path.Combine(AppContext.BaseDirectory, "Data", "firmware-manifest.json");
                var json = File.ReadAllText(manifestPath);
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.GetProperty("models").TryGetProperty(modelCode, out var modelEntry))
                {
                    return Results.NotFound(new { error = $"No firmware entries tracked for model '{modelCode}'." });
                }

                JsonElement? latest = null;
                long latestDate = long.MinValue;
                foreach (var fw in modelEntry.GetProperty("firmwares").EnumerateArray())
                {
                    var date = fw.TryGetProperty("date", out var d) && d.TryGetInt64(out var dv) ? dv : 0;
                    if (date > latestDate)
                    {
                        latestDate = date;
                        latest = fw.Clone();
                    }
                }

                if (latest == null) return Results.StatusCode(StatusCodes.Status502BadGateway);

                return Results.Json(new
                {
                    version = latest.Value.GetProperty("version").GetString(),
                    changes = latest.Value.TryGetProperty("changes", out var c) ? c.GetString() : null,
                    url = latest.Value.GetProperty("url").GetString(),
                    publishedAt = DateTimeOffset.FromUnixTimeSeconds(latestDate),
                    modelStatus = modelEntry.GetProperty("status").GetString(),
                    source = "Our own tracked copy (Data/firmware-manifest.json), seeded from jbatonnet/Rinkhals.Firmwares -- a community mirror, not Anycubic's own server.",
                });
            }
            catch (Exception ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status500InternalServerError);
            }
        });

        app.MapPost("/api/files/delete", async (DeleteFileRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            var action = req.Target switch
            {
                "local" => "deleteLocal",
                "usb" => "deleteUdisk",
                _ => null,
            };
            if (action == null || string.IsNullOrWhiteSpace(req.FileName))
                return Results.BadRequest(new { error = "target must be 'local' or 'usb', filename is required" });

            if (req.Target == "local" && state.Filename == req.FileName)
                return Results.BadRequest(new { error = "Refusing to delete the file for the current print job." });

            var response = await mqtt.SendFileCommandAsync(action, new { path = req.Path ?? "/", filename = req.FileName }, ct);
            return response == null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(new { ok = true });
        });

        app.MapPost("/api/print/start", async (StartPrintRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FileName))
                return Results.BadRequest(new { error = "filename is required" });

            if (state.State is "printing" or "paused")
                return Results.BadRequest(new { error = $"A print is already {state.State}. Stop it before starting another." });
            if (mqtt.Moving)
                return Results.Conflict(new { error = "The printer is moving (a manual move or the camera calibration). Try again when it is done." });

            var sent = await mqtt.SendPrintStartAsync(req.FileName, req.Path ?? "/", ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPost("/api/light", async (LightRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            var lightType = req.LightType ?? state.LightType ?? 1;
            var sent = await mqtt.SendLightControlAsync(lightType, req.On, req.Brightness ?? 100, ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet("/api/drying/presets", () => Results.Ok(DryingPresets.All.Select(p =>
            new { p.Id, p.Name, p.TargetTemp, p.Hours, Ace2TargetTemp = p.TemperatureFor(DryingPresets.Ace2ProMaxTemp) })));

        app.MapPost("/api/drying", async (DryingRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            var targetTemp = req.TargetTemp ?? 50;
            var durationMinutes = req.DurationMinutes ?? 480;
            var boxes = state.AceBoxes;
            var box = req.BoxId is int boxId ? boxes.FirstOrDefault(b => b.Id == boxId) : boxes.FirstOrDefault();
            if (req.BoxId.HasValue && box == null)
                return Results.BadRequest(new { error = "The selected ACE was not detected." });

            var maxTemp = box?.MaxDryingTemp ?? DryingPresets.AceProMaxTemp;
            if (req.On && !DryingPresets.IsValidCycle(targetTemp, durationMinutes, maxTemp))
                return Results.BadRequest(new { error = $"Choose {DryingPresets.MinTemp}–{maxTemp} °C and a drying time from 1 to 24 hours." });

            var sent = await mqtt.SendDryingControlAsync(box?.Id ?? 0, req.On, targetTemp, durationMinutes, ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        // Advanced/secondary features (13/09/2026) -- kept off the main dashboard deliberately (that page
        // is for monitoring only), live on the separate advanced.html page instead. Each type/action pair
        // below was found as a real, literal string in gkapi's own binary (not guessed) unless its own
        // comment says otherwise -- see advanced.html for the per-feature confidence badge shown to the user.
        // Fire-and-forget (14/09/2026, see SendGenericCommandAsync's own comment): live testing showed
        // this genuinely disables the steppers on real hardware, but the printer never sends back a
        // msgid-matched reply the way file/video queries do, so waiting for one via SendGenericQueryAsync
        // always timed out and reported a false "no connection" failure despite a fully live session.
        app.MapPost("/api/advanced/disable-steppers", async (MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var sent = await mqtt.SendGenericCommandAsync("axis", "turnOff", null, ct);
            return sent
                ? Results.Json(new { ok = true, sent = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet("/api/advanced/position", async (MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var response = await mqtt.SendGenericQueryAsync("axis", "query", null, ct);
            return response == null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Json(new { ok = true, raw = response });
        });

        // Fire-and-forget, same reasoning as disable-steppers above.
        app.MapPost("/api/advanced/feed-filament", async (FeedFilamentRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            // Field names (box_id, slot_index) confirmed real via gkapi's own struct tags; the overall
            // shape (flat under data, vs. nested like the confirmed multiColorBox:setDry command) is not
            // confirmed. Update, 14/09/2026: live testing with box_id hardcoded to 0 published fine but fed
            // nothing physically -- now defaults to the real ACE Pro's own reported box id (the detected box ID,
            // captured from live multiColorBox reports) instead of guessing 0, still overridable by the
            // caller. Whether that alone makes it actually feed is unconfirmed.
            if (state.ResolveAceBoxId(req.BoxId) is not int boxId)
                return Results.BadRequest(new { error = "The selected ACE was not detected." });
            var sent = await mqtt.SendGenericCommandAsync("multiColorBox", "feedFilament",
                new { box_id = boxId, slot_index = req.SlotIndex }, ct);
            return sent
                ? Results.Json(new { ok = true, sent = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        // GUESS, not wire-confirmed (unlike feedFilament above): "unwindFilament" mirrors feedFilament's
        // confirmed naming by symmetry only -- no literal "multiColorBox:unwindFilament" string was found
        // in gkapi's own binary. A genuine separate UnwindFilament controller method does exist
        // (printerApi/controller/filament_hub.FilamentHubController.UnwindFilament), but it's unconfirmed
        // whether that's reachable this way at all, or only via the still-undeciphered port-80 API. Wired
        // in anyway at Jason's request as a clearly-labeled experiment -- advanced.html marks this "guess"
        // tier, distinct from feedFilament's "wire-confirmed" tier.
        // Fire-and-forget, same reasoning as disable-steppers above.
        app.MapPost("/api/advanced/unwind-filament", async (FeedFilamentRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            if (state.ResolveAceBoxId(req.BoxId) is not int boxId)
                return Results.BadRequest(new { error = "The selected ACE was not detected." });
            var sent = await mqtt.SendGenericCommandAsync("multiColorBox", "unwindFilament",
                new { box_id = boxId, slot_index = req.SlotIndex }, ct);
            return sent
                ? Results.Json(new { ok = true, sent = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPost("/api/print/settings", async (PrintSettingsRequest req, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var settings = new Dictionary<string, object>();
            if (req.TargetNozzleTemp is { } nozzle) settings["target_nozzle_temp"] = nozzle;
            if (req.TargetHotbedTemp is { } bed) settings["target_hotbed_temp"] = bed;
            if (req.FanSpeedPct is { } fan) settings["fan_speed_pct"] = fan;
            if (req.PrintSpeedMode is { } speed) settings["print_speed_mode"] = speed;
            if (settings.Count == 0) return Results.BadRequest(new { error = "at least one setting is required" });

            var sent = await mqtt.SendPrintUpdateAsync(settings, ct);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet("/api/files/thumbnail", async (string target, string fileName, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(fileName)) return Results.BadRequest(new { error = "fileName is required" });
            var root = target == "usb" ? "udisk" : "local";

            var response = await mqtt.SendFileCommandAsync("fileDetails", new { root, filename = fileName }, ct, useWebTopic: true);
            if (response == null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!response.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("file_details", out var details) || details.ValueKind != JsonValueKind.Object)
            {
                return Results.NotFound(new { error = "No thumbnail in response." });
            }

            var thumbBase64 = FileThumbnail(details);
            return thumbBase64 == null
                ? Results.NotFound(new { error = "No thumbnail in response." })
                : Results.Ok(new { thumbnailBase64 = thumbBase64 });
        });

        app.MapPost("/api/files/upload", async (HttpRequest req, MqttMonitorService mqtt, PrinterState state, ILoggerFactory lf, CancellationToken ct) =>
        {
            var logger = lf.CreateLogger("FileUpload");
            if (string.IsNullOrEmpty(state.FileUploadUrl))
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            if (!req.HasFormContentType) return Results.BadRequest(new { error = "multipart form upload required" });
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Results.BadRequest(new { error = "no file provided" });

            await using var fileStream = file.OpenReadStream();
            var result = await PrinterFileUploader.UploadAsync(state.FileUploadUrl, file.FileName, fileStream, file.Length, logger, ct);
            return result.Ok
                ? Results.Ok(new { ok = true, printerResponse = result.PrinterResponse })
                : Results.StatusCode(result.StatusCode);
        });
    }

    /// <summary>The base64 image in a fileDetails reply. A file without a thumbnail (e.g. sent from
    /// Slicer Next) comes back with empty strings for every field (#89): that is no image.</summary>
    internal static string? FileThumbnail(JsonElement details)
    {
        foreach (var key in new[] { "png_image", "thumbnail" })
            if (details.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                && value.GetString() is { Length: > 0 } image)
                return image;
        return null;
    }
}
