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
            });
        });

        app.MapGet("/api/plate/{image}.jpg", (string image, HttpResponse response) =>
        {
            if (appSettings.ActivePrinter is not { } printer || image is not ("reference" or "current")) return Results.NotFound();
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
            return await plate.CaptureReferenceAsync(printer, ct, replaceAll: true)
                ? Results.Ok(new { ok = true })
                : Results.Json(new { error = "The camera gave no picture." }, statusCode: StatusCodes.Status502BadGateway);
        });

        app.MapPut("/api/plate/settings", (PlateCheckSettings? request) =>
        {
            if (request == null) return Results.BadRequest(new { error = "settings required" });
            if (request.Zone is { } zone && !PlateZone.IsValid(zone))
                return Results.BadRequest(new { error = $"Draw a zone with 3 to {PlateZone.MaxPoints} distinct corners and no crossing sides. The zone must cover part of the picture." });
            if (appSettings.ActivePrinter is not { } printer) return Results.Conflict(new { error = "no active printer" });
            var index = appSettings.Printers.FindIndex(p => p.Id == printer.Id);
            appSettings.Printers[index] = printer with { PlateCheck = request.Normalized() };
            appSettings.Save();
            return Results.Ok(appSettings.Printers[index].PlateCheck);
        });
    }
}
