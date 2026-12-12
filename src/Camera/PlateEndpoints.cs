namespace KobraLanMonitor;

/// <summary>The camera check of the build plate (#81) for the queue page and the dashboard.</summary>
internal static class PlateEndpoints
{
    internal static void MapPlateEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        app.MapGet("/api/plate", (PlateCheckService plate) =>
        {
            if (appSettings.ActivePrinter is not { } printer) return Results.Json(new { enabled = false });
            var settings = plate.Settings(printer);
            return Results.Json(new
            {
                enabled = settings.Enabled,
                settings,
                thresholdPercent = Math.Round(PlateComparison.ThresholdPercent(settings.Sensitivity), 2),
                hasReference = plate.HasReference(printer.Id),
                referenceAt = plate.ReferenceAt(printer.Id),
                result = plate.LastResult(printer.Id),
                calibrated = plate.CalibrationInfo(printer.Id),
                calibration = plate.CalibrationStatus(printer.Id),
                hasOverlay = File.Exists(PlateCheckService.ImagePath(printer.Id, "calibration")),
                heights = PlateCheckService.ImageHeights(printer.Id),
            });
        });

        // A picture of the empty plate at one height, in tenths of a mm (as listed in heights).
        app.MapGet("/api/plate/heights/{tenths:int}.jpg", (int tenths, HttpResponse response) =>
        {
            if (appSettings.ActivePrinter is not { } printer ||
                PlateCheckService.HeightImagePath(printer.Id, tenths) is not { } path) return Results.NotFound();
            response.Headers.CacheControl = "no-store";
            return Results.File(path, "image/jpeg");
        });

        // The plate must be empty: the printer moves it through its whole height.
        app.MapPost("/api/plate/calibrate", (PlateCheckService plate) =>
        {
            if (appSettings.ActivePrinter is not { } printer) return Results.Conflict(new { error = "no active printer" });
            return plate.StartCalibration(printer) is { } error
                ? Results.Conflict(new { error })
                : Results.Accepted("/api/plate", new { ok = true });
        });

        app.MapPost("/api/plate/calibrate/cancel", (PlateCheckService plate) =>
            appSettings.ActivePrinter is { } printer && plate.CancelCalibration(printer.Id)
                ? Results.Ok(new { ok = true })
                : Results.Conflict(new { error = "No calibration is running." }));

        app.MapGet("/api/plate/{image}.jpg", (string image, HttpResponse response) =>
        {
            if (appSettings.ActivePrinter is not { } printer || image is not ("reference" or "current" or "calibration")) return Results.NotFound();
            var path = PlateCheckService.ImagePath(printer.Id, image);
            if (!File.Exists(path)) return Results.NotFound();
            response.Headers.CacheControl = "no-store";
            return Results.File(path, "image/jpeg");
        });

        app.MapPost("/api/plate/check", async (PlateCheckService plate, CancellationToken ct) =>
            appSettings.ActivePrinter is { } printer ? Results.Json(await plate.CheckAsync(printer, ct)) : Results.Conflict(new { error = "no active printer" }));

        // "The plate is empty right now": take a new reference picture without confirming the plate.
        app.MapPost("/api/plate/reference", async (PlateCheckService plate, PrinterState state, CancellationToken ct) =>
        {
            if (appSettings.ActivePrinter is not { } printer) return Results.Conflict(new { error = "no active printer" });
            if (PrinterStates.IsBusy(state.State)) return Results.Conflict(new { error = "Not while the printer is busy." });
            if (plate.Calibrating) return Results.Conflict(new { error = "Not while the camera is being calibrated." });
            return await plate.CaptureReferenceAsync(printer, ct, replaceAll: true)
                ? Results.Ok(new { ok = true })
                : Results.Json(new { error = "The camera gave no picture." }, statusCode: StatusCodes.Status502BadGateway);
        });

        app.MapPut("/api/plate/settings", async (PlateCheckSettings? request, PlateCheckService plate, CancellationToken ct) =>
        {
            if (request == null) return Results.BadRequest(new { error = "settings required" });
            if (request.Zone is { } zone && !PlateZone.IsValid(zone))
                return Results.BadRequest(new { error = $"Draw a zone with 3 to {PlateZone.MaxPoints} distinct corners and no crossing sides. The zone must cover part of the picture." });
            if (appSettings.ActivePrinter is not { } printer) return Results.Conflict(new { error = "no active printer" });
            var index = appSettings.Printers.FindIndex(p => p.Id == printer.Id);
            if (request.ZoneZ is { } zoneZ && !double.IsFinite(zoneZ))
                return Results.BadRequest(new { error = "zoneZ must be a height in mm" });
            // A zone follows the plate only when drawn on a calibration picture.
            var calibrated = PlateCheckService.ImageHeights(printer.Id).Count > 0;
            var settings = (request.Zone != null && calibrated ? request : request with { ZoneZ = null }).Normalized();
            appSettings.Printers[index] = printer with { PlateCheck = settings };
            appSettings.Save();
            var track = await plate.FollowZoneAsync(printer, settings, ct);
            return Results.Ok(new
            {
                settings,
                followed = track == null ? null : new { heights = track.Heights.Count, lost = track.Lost.Length },
            });
        });

        // The detection zone at every calibrated height (tenths of a mm), for the settings page.
        app.MapGet("/api/plate/zones", (PlateCheckService plate) =>
        {
            if (appSettings.ActivePrinter is not { } printer) return Results.NotFound();
            var track = plate.ZoneTrack(printer.Id, plate.Settings(printer));
            return track == null ? Results.Json(new { zoneZ = (double?)null }) : Results.Json(new
            {
                zoneZ = track.ZoneZ,
                heights = track.Heights.ToDictionary(h => h.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), h => h.Value),
                lost = track.Lost,
            });
        });
    }
}
