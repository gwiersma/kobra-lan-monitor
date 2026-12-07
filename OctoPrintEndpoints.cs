namespace KobraLanMonitor;

/// <summary>The OctoPrint-compatible upload that slicers use.</summary>
internal static class OctoPrintEndpoints
{
    internal static void MapOctoPrintEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        // --- OctoPrint-compatible slicer upload ---
        // The minimal subset OrcaSlicer-based slicers (incl. Anycubic Slicer Next) use with host type
        // "Octo/Klipper" (src/slic3r/Utils/OctoPrint.cpp): GET /api/version as the connection test (must
        // return JSON with "api", and a "text" starting with "OctoPrint"), then a multipart POST to
        // /api/files/local with fields file, path and print ("true" for Upload and Print).

        app.MapGet("/api/version", () => Results.Json(new
        {
            api = "0.1",
            server = "1.10.0",
            text = "OctoPrint 1.10.0 (Kobra LAN Monitor)",
        }));

        app.MapPost("/api/files/local", async (HttpRequest req, PrintQueueService queue, ILoggerFactory lf, CancellationToken ct) =>
        {
            if (appSettings.ActivePrinter == null) return Results.Conflict(new { error = "no active printer" });
            if (!req.HasFormContentType) return Results.BadRequest(new { error = "multipart form upload required" });
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Results.BadRequest(new { error = "no file provided" });
            if (!PrintQueueService.IsAllowedFile(file.FileName))
                return Results.Json(new { error = "only .gcode and .gcode.3mf files can be queued" }, statusCode: StatusCodes.Status415UnsupportedMediaType);

            // "Upload" only stores the job (held); "Upload and Print" puts it in line, where the normal
            // queue rules apply -- including waiting for the plate to be confirmed clear.
            var print = string.Equals(form["print"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
            await using var stream = file.OpenReadStream();
            QueueJob? job;
            try { job = await queue.AddAsync(file.FileName, stream, ct, hold: !print); }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            if (job == null) return Results.Conflict(new { error = "no active printer" });

            lf.CreateLogger("SlicerUpload").LogInformation("Slicer upload {FileName} (print={Print})", job.FileName, print);
            return Results.Json(new
            {
                done = true,
                files = new { local = new { name = job.FileName, origin = "local" } },
            }, statusCode: StatusCodes.Status201Created);
        });
    }
}
