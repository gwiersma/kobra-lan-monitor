using System.Text.Json;

namespace Kobracharmer;

/// <summary>Talking to the active printer: camera stream, print start/stop and settings, files, firmware,
/// light, ACE drying and the advanced commands.</summary>
internal static class PrinterControlEndpoints
{
    internal static void MapPrinterControlEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        app.MapGet("/api/stream.mjpg", (HttpContext ctx, MqttMonitorService mqtt, ILoggerFactory lf) =>
            CameraStreamHandler.StreamAsync(ctx, appSettings, app.Configuration, mqtt, lf.CreateLogger("CameraStream")));
        // The same picture as H.264 video, for Home Assistant (WebRTC).
        app.MapGet("/api/stream.ts", (HttpContext ctx, MqttMonitorService mqtt, ILoggerFactory lf) =>
            CameraStreamHandler.StreamAsync(ctx, appSettings, app.Configuration, mqtt, lf.CreateLogger("CameraStream"), video: true));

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

        app.MapGet("/api/print/objects", async (ObjectSkipping skipping, CancellationToken ct) => Results.Ok(await skipping.ViewAsync(ct)));

        app.MapPost("/api/print/objects/skip", async (SkipObjectsRequest req, ObjectSkipping skipping, CancellationToken ct) =>
        {
            var outcome = await skipping.SkipAsync(req.Print, req.Names, ct);
            return outcome.Error == null ? Results.Ok(new { ok = true }) : Results.Json(new { error = outcome.Error }, statusCode: outcome.Status);
        });

        app.MapPost("/api/print/move", async (AxisMoveRequest req, MqttMonitorService mqtt, PrinterState state) =>
        {
            var outcome = await PrinterMoves.RunAsync(mqtt, state, appSettings, req.PrinterId, req.Axis, req.DistanceMm);
            return outcome.Ok ? Results.Ok(new { ok = true }) : Results.Json(new { error = outcome.Error }, statusCode: outcome.Status);
        });

        app.MapGet("/api/files", async (string target, string? path, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var action = target switch
            {
                "local" => "listLocal",
                "usb" => "listUdisk",
                _ => null,
            };
            if (action == null) return Results.BadRequest(new { error = "target must be 'local' or 'usb'" });

            var response = await mqtt.SendFileCommandAsync(action, new { path = string.IsNullOrEmpty(path) ? "/" : path }, ct);
            if (response == null) return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);

            var files = FileListParser.Parse(response.Value);
            return Results.Json(files);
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

        app.MapPost("/api/print/start", async (StartPrintRequest req, MqttMonitorService mqtt, PrinterState state, PrintQueueService queue, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.FileName))
                return Results.BadRequest(new { error = "filename is required" });

            // The start command only knows local files here: the value for USB isn't documented anywhere, and
            // without it the printer could start a local file with the same name.
            if (req.Target is not (null or "local"))
                return Results.BadRequest(new { error = "A file on USB can only be started on the printer's own screen." });

            if (state.State is "printing" or "paused")
                return Results.BadRequest(new { error = $"A print is already {state.State}. Stop it before starting another." });
            if (mqtt.Moving)
                return Results.Conflict(new { error = "The printer is moving (a manual move or the camera calibration). Try again when it is done." });

            if (req.StartOptions is { HasValidDrying: false })
                return Results.BadRequest(new { error = "Choose a drying preset and a duration from 1 to 24 hours." });

            var metadata = req.JobId == null ? null : queue.Find(req.JobId)?.Metadata;
            var (mapping, error) = AceMapping.ForStoredFile(metadata, req.Slots, state.AceBoxes);
            if (error != null) return Results.BadRequest(new { error });

            var sent = await queue.StartStoredFileAsync(req.FileName, req.Path ?? "/", req.StartOptions, ct, mapping, req.Slots);
            return sent
                ? Results.Ok(new { ok = true })
                : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        });

        app.MapPost("/api/light", async (LightRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
        {
            var lightType = req.LightType ?? state.LightType ?? 1;
            return (await mqtt.SetLightAsync(lightType, req.On, req.Brightness ?? 100, ct)).ToResult();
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

            return (await mqtt.SetDryingAsync(box?.Id ?? 0, req.On, targetTemp, durationMinutes, ct)).ToResult();
        });

        app.MapPost("/api/ace/auto-feed", async (AutoFeedRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
            state.AceBoxes.Any(box => box.Id == req.BoxId)
                ? (await mqtt.SetAutoFeedAsync(req.BoxId, req.On, ct)).ToResult()
                : Results.BadRequest(new { error = "The selected ACE was not detected." }));

        app.MapPost("/api/ace/feed", async (FeedRequest req, PrinterChores chores, CancellationToken ct) =>
            ToResult(await chores.FeedAsync(req.BoxId, req.Slot, req.Action, ct)));

        app.MapPost("/api/calibration", async (CalibrationRequest req, PrinterChores chores, CancellationToken ct) =>
            ToResult(await chores.CalibrateAsync(req.Items, ct)));

        app.MapGet("/api/advanced/position", async (MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var response = await mqtt.SendGenericQueryAsync("axis", "query", null, ct);
            return response == null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Json(new { ok = true, raw = response });
        });

        app.MapPost("/api/print/settings", async (PrintSettingsRequest req, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            var settings = new PrintSettings(req.TargetNozzleTemp, req.TargetHotbedTemp, req.FanSpeedPct, req.PrintSpeedMode,
                req.AuxFanSpeedPct, req.BoxFanSpeedPct);
            if (new[] { req.FanSpeedPct, req.AuxFanSpeedPct, req.BoxFanSpeedPct }.Any(speed => speed is < 0 or > 100))
                return Results.BadRequest(new { error = "Choose a fan speed from 0 to 100%." });
            if (settings.IsEmpty) return Results.BadRequest(new { error = "at least one setting is required" });
            return (await mqtt.SendPrintSettingsAsync(settings, ct)).ToResult();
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

    private static IResult ToResult(PrinterMoves.Outcome outcome) => outcome.Ok
        ? Results.Ok(new { ok = true })
        : Results.Json(new { error = outcome.Error }, statusCode: outcome.Status);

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
