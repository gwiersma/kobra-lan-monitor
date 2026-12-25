namespace Kobracharmer;

/// <summary>The print queue of the active printer: jobs, ACE slots, start options, thumbnails and layers.</summary>
internal static class QueueEndpoints
{
    internal static void MapQueueEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        // --- Print queue (active printer) ---

        app.MapGet("/api/queue", (PrintQueueService queue, PlateCheckService plate) =>
        {
            var view = queue.View();
            return Results.Json(appSettings.ActivePrinter is { } printer
                ? view with { PlateBlockReason = plate.QueueBlockReason(printer, view) }
                : view);
        });

        app.MapPost("/api/queue", async (HttpRequest req, PrintQueueService queue, AppSettings settings, CancellationToken ct) =>
        {
            if (settings.ActivePrinter == null) return Results.Conflict(new { error = "no active printer" });
            if (!req.HasFormContentType) return Results.BadRequest(new { error = "multipart form upload required" });
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Results.BadRequest(new { error = "no file provided" });
            if (!PrintQueueService.IsAllowedFile(file.FileName))
                return Results.Json(new { error = "only .gcode and .gcode.3mf files can be queued" }, statusCode: StatusCodes.Status415UnsupportedMediaType);

            await using var stream = file.OpenReadStream();
            try
            {
                var job = await queue.AddAsync(file.FileName, stream, ct);
                return job == null ? Results.Conflict(new { error = "no active printer" }) : Results.Json(job, statusCode: StatusCodes.Status201Created);
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });

        app.MapGet("/api/queue/storage", (PrintQueueService queue) => Results.Ok(queue.Storage()));

        app.MapDelete("/api/queue/{id}", (string id, PrintQueueService queue) => queue.Remove(id) switch
        {
            PrintQueue.RemoveResult.Removed => Results.NoContent(),
            PrintQueue.RemoveResult.Active => Results.Conflict(new { error = "this job is being printed and can't be removed" }),
            _ => Results.NotFound(),
        });

        app.MapPost("/api/queue/{id}/release", (string id, PrintQueueService queue) => queue.Release(id)
            ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "this job isn't on hold" }));

        app.MapGet("/api/queue/{id}/thumbnail", (string id, PrintQueueService queue, HttpResponse response) =>
        {
            if (queue.Thumbnail(id, out var pending) is { } thumb) return Results.File(thumb.Path, thumb.ContentType);
            if (!pending) return Results.NotFound();
            // Still rendering in the background (#59): ask the browser to try again shortly.
            response.Headers.RetryAfter = "2";
            response.Headers.CacheControl = "no-store";
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });

        // ACE slot mapping per queue job (#25).
        app.MapGet("/api/queue/{id}/mapping", (string id, PrintQueueService queue, PrinterState state) =>
        {
            if (queue.Find(id) is not { } job) return Results.NotFound();
            var boxes = state.AceBoxes;
            var mapping = job.SlotMapping ?? AceMapping.Suggest(job.Metadata, boxes);
            return Results.Ok(new
            {
                saved = job.SlotMapping != null,
                multiColour = AceMapping.IsMultiColour(job.Metadata),
                filaments = AceMapping.Describe(job.Metadata, mapping, boxes),
                slots = boxes.SelectMany(box => (box.Slots ?? []).Select(slot => new
                {
                    box = box.Id, slot = slot.Index, type = slot.Type, colour = slot.ColorHex, usable = slot.Usable && slot.Type != "",
                    remaining = slot.RemainingPercent, remainingGrams = slot.RemainingGrams,
                })),
            });
        });

        app.MapPut("/api/queue/{id}/mapping", (string id, SlotMappingRequest request, PrintQueueService queue, PrinterState state) =>
        {
            if (queue.Find(id) is not { } job) return Results.NotFound();
            if (!job.IsPending) return Results.Conflict(new { error = "Only waiting or held jobs can change their slots." });
            if (request.Assignments is { } assignments && AceMapping.Validate(job.Metadata, assignments, state.AceBoxes) is { } error)
                return Results.BadRequest(new { error });
            return queue.SetSlotMapping(id, request.Assignments) ? Results.NoContent() : Results.Conflict(new { error = "The job changed. Try again." });
        });

        // Print-start options per queue job, and the active printer's defaults (#57).
        app.MapPut("/api/queue/{id}/start-options", (string id, PrintStartOptions? request, PrintQueueService queue) =>
        {
            if (queue.Find(id) is not { } job) return Results.NotFound();
            if (!job.IsPending) return Results.Conflict(new { error = "Only waiting or held jobs can change their start options." });
            if (request is { HasValidDrying: false })
                return Results.BadRequest(new { error = "Choose a drying preset and a duration from 1 to 24 hours." });
            return queue.SetStartOptions(id, request) ? Results.NoContent() : Results.Conflict(new { error = "The job changed. Try again." });
        });

        app.MapPut("/api/printer/start-options", (PrintStartOptions? request) =>
        {
            if (request is { HasValidDrying: false })
                return Results.BadRequest(new { error = "Choose a drying preset and a duration from 1 to 24 hours." });
            lock (appSettings)
            {
                var index = appSettings.Printers.FindIndex(p => p.Id == appSettings.ActivePrinterId);
                if (index < 0) return Results.NotFound(new { error = "No active printer." });
                appSettings.Printers[index] = appSettings.Printers[index] with { StartOptions = request is { IsEmpty: false } ? request : null };
                appSettings.Save();
            }
            return Results.NoContent();
        });

        // Layer viewer (#60): the index, then simplified moves for the layers the browser draws.
        app.MapGet("/api/queue/{id}/layers", async (string id, PrintQueueService queue, CancellationToken ct) =>
            await queue.LayersAsync(id, ct) is { } index
                ? Results.Ok(new { bounds = index.Bounds, bed = index.Bed, layers = index.Layers.Select(layer => new { z = layer.Z, segments = layer.Segments }) })
                : Results.NotFound());

        app.MapGet("/api/queue/{id}/layers/data", async (string id, string? layers, PrintQueueService queue, HttpResponse response, CancellationToken ct) =>
        {
            if (await queue.LayersAsync(id, ct) is not { } index) return Results.NotFound();
            var numbers = new List<int>();
            foreach (var part in (layers ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var range = part.Split('-');
                if (range.Length is < 1 or > 2 || !int.TryParse(range[0], out var from) || !int.TryParse(range[^1], out var to) || to < from)
                    return Results.BadRequest(new { error = "layers is a list like 0-10,12" });
                for (var number = from; number <= to && numbers.Count < 100_000; number++) numbers.Add(number);
            }
            response.ContentType = "application/octet-stream";
            response.Headers.CacheControl = "private, max-age=3600";
            // At most ~16 MB per response; the browser asks again for what's missing.
            await GcodeLayers.CopyLayersAsync(queue.LayersPath(id), index, numbers, response.Body, 16 << 20, ct);
            return Results.Empty;
        });

        app.MapGet("/api/queue/{id}/gcode", (string id, PrintQueueService queue) =>
            queue.GcodePath(id) is { } path ? Results.File(path, "text/x-gcode", enableRangeProcessing: true) : Results.NotFound());

        app.MapPost("/api/queue/{id}/move", (string id, MoveJobRequest req, PrintQueueService queue) =>
            req.Direction is "up" or "down" && queue.Move(id, req.Direction == "up" ? -1 : 1)
                ? Results.Ok(new { ok = true })
                : Results.Conflict(new { error = "this job can't move that way" }));

        app.MapPost("/api/queue/{id}/copies", (string id, SetCopiesRequest req, PrintQueueService queue) =>
            queue.SetCopies(id, req.Copies)
                ? Results.Ok(new { ok = true })
                : Results.BadRequest(new { error = $"copies must be 1-{PrintQueue.MaxCopies} and more than the copies already printed" }));

        app.MapPost("/api/queue/{id}/requeue", (string id, PrintQueueService queue) => queue.Requeue(id)
            ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "only finished jobs can be queued again" }));

        app.MapPost("/api/queue/{id}/accept-low-filament", (string id, PrintQueueService queue) => queue.AcceptLowFilament(id)
            ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "only waiting jobs can be accepted" }));

        app.MapPost("/api/queue/pause", (PrintQueueService queue) =>
            queue.SetPaused(true) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));

        app.MapPost("/api/queue/clear", (PrintQueueService queue) => Results.Ok(new { removed = queue.ClearPending() }));

        app.MapPost("/api/queue/resume", (PrintQueueService queue) =>
            queue.SetPaused(false) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));

        app.MapPost("/api/queue/plate-cleared", (PrintQueueService queue) => queue.ConfirmPlateClear()
            ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "the printer is busy or not connected" }));
    }
}
