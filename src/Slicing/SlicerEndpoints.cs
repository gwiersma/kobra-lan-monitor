using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.Http.Features;

namespace Kobracharmer;

internal static class SlicerEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static void MapSlicerEndpoints(this WebApplication app)
    {
        var routes = app.MapGroup("/api/slicer");
        routes.MapGet("", async (SlicerClient slicer, SliceJobs jobs, SliceProfiles profiles,
            AppSettings settings, CancellationToken ct) =>
        {
            var info = await slicer.InfoAsync(ct);
            return Results.Ok(new
            {
                available = info != null,
                info,
                jobs = jobs.ForPrinter(settings.ActivePrinterId),
                printerId = settings.ActivePrinter?.Id,
                printerName = settings.ActivePrinter?.Name,
                selection = settings.ActivePrinter?.SliceProfiles,
                profiles = info == null ? [] : profiles.List().Select(preset => new { preset.Id, preset.Name }).ToArray(),
            });
        });

        routes.MapPost("/project", async (HttpContext context, AppSettings settings, PrinterState state, CancellationToken ct) =>
        {
            var printer = settings.ActivePrinter;
            if (printer == null) return Results.Conflict(new { error = "No active printer." });
            SetBodyLimit(context, SlicerClient.MaxModelBytes + 64 * 1024);
            if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "Multipart form upload required." });
            var file = (await context.Request.ReadFormAsync(ct)).Files.GetFile("file");
            if (file == null || file.Length == 0 || !IsProject(file.FileName))
                return Results.BadRequest(new { error = "Choose a non-empty 3MF project." });
            if (file.Length > SlicerClient.MaxModelBytes) return TooLarge();
            try
            {
                using var stream = file.OpenReadStream();
                var project = SlicerArchive.ReadProject(stream);
                return Results.Ok(new { project.PrinterModel, project.Plates, warning = ModelWarning(project, printer, state) });
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException or JsonException)
            {
                return InvalidProject(ex);
            }
        });

        routes.MapPost("/jobs", async (HttpContext context, SlicerClient slicer, SliceJobs jobs,
            SliceProfiles profiles, SliceImports sliceImports, AppSettings settings, PrinterState state, PrintQueueService queue,
            CancellationToken ct) =>
        {
            var printer = settings.ActivePrinter;
            if (printer == null) return Results.Conflict(new { error = "No active printer." });

            SetBodyLimit(context, SlicerClient.MaxModelBytes + 64 * 1024);
            if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "Multipart form upload required." });
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0 ||
                Path.GetExtension(file.FileName).ToLowerInvariant() is not (".stl" or ".3mf" or ".step" or ".stp"))
                return Results.BadRequest(new { error = "Choose a non-empty STL, STEP or 3MF file." });
            if (file.Length > SlicerClient.MaxModelBytes) return TooLarge();

            await using var model = file.OpenReadStream();
            if (SlicerArchive.IsSliced(file.FileName))
            {
                try
                {
                    var queued = await queue.AddArchiveAsync(printer, file.FileName, model, ct);
                    return Results.Json(new { queued }, statusCode: 201);
                }
                catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }
            }

            if (await slicer.InfoAsync(ct) == null)
                return Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);

            SlicePreset? preset = null;
            SliceChoice? choice = null;
            Dictionary<string, JsonElement>? importedProfiles = null;
            if (form.TryGetValue("profile", out var value) && !string.IsNullOrEmpty(value))
            {
                if (!Guid.TryParse(value, out var id) || (preset = profiles.Find(id)) == null)
                    return Results.BadRequest(new { error = "The selected profile no longer exists." });
            }
            else if (!string.IsNullOrEmpty(form["machine"]))
            {
                choice = new SliceChoice(form["machine"].ToString(), form["process"].ToString(), form["filament"].ToString());
                if (printer.SliceProfiles is not { } selection || !SlicerCatalog.IsEnabled(selection, choice))
                    return Results.BadRequest(new { error = "Choose a printer, process and filament profile enabled for this printer." });
                RememberChoice(settings, printer.Id, choice);
                foreach (var (kind, name) in new[] { ("machine", choice.Machine), ("process", choice.Process), ("filament", choice.Filament) })
                    if (sliceImports.Find(kind, name) is { } imported)
                        (importedProfiles ??= new())[kind] = imported.Profile;
            }

            var plate = 0;
            int[]? plates = null;
            string? warning = null;
            if (IsProject(file.FileName))
            {
                if (form.TryGetValue("plate", out var selection) && (!int.TryParse(selection.ToString(), out plate) || plate < 0))
                    return Results.BadRequest(new { error = "Choose a plate from this project, or all plates." });

                try
                {
                    var project = SlicerArchive.ReadProject(model);
                    model.Position = 0;
                    if (plate > project.Plates.Length)
                        return Results.BadRequest(new { error = "The selected plate is not in this project." });
                    plates = plate > 0 ? [plate] : project.Plates.Select(item => item.Number).ToArray();
                    warning = ModelWarning(project, printer, state);
                    if (warning != null && !string.Equals(form["confirmedPrinterModel"].ToString(), warning, StringComparison.Ordinal))
                        return Results.Conflict(new { error = warning });
                }
                catch (Exception ex) when (ex is InvalidDataException or XmlException or JsonException)
                {
                    return InvalidProject(ex);
                }
            }

            SliceOptions? options = null;
            if (!string.IsNullOrEmpty(form["options"]))
            {
                try { options = JsonSerializer.Deserialize<SliceOptions>(form["options"].ToString(), JsonOptions); }
                catch (JsonException) { return Results.BadRequest(new { error = "Invalid slice options." }); }
                if (options?.Validate() is { } invalid) return Results.BadRequest(new { error = invalid });
                if ((options is { ChangesSettings: true } || options?.AutoOrient == true) && IsProject(file.FileName))
                    return Results.BadRequest(new { error = "Slice options don't apply to 3MF projects: they use their own settings." });
            }

            var job = await jobs.SubmitAsync(printer, file.FileName, model, preset?.Settings, ct, choice, plates, plate, warning, options, importedProfiles);
            return job == null ? Results.Conflict(new { error = "The slice queue is full. Try again shortly." })
                : Results.Json(job, statusCode: 202);
        });

        routes.MapGet("/options", async (string? process, SlicerClient slicer, CancellationToken ct) =>
            await slicer.OptionValuesAsync(process, ct) is { } values ? Results.Ok(values)
                : Results.Json(new { error = "The slicer is unavailable or doesn't know this profile." }, statusCode: 503));

        routes.MapGet("/option-presets", (AppSettings settings) => Results.Ok(settings.SliceOptionPresets));
        routes.MapPost("/option-presets", (SaveOptionPreset? request, AppSettings settings) =>
        {
            var name = request?.Name?.Trim();
            if (request?.Options == null || string.IsNullOrEmpty(name) || name.Length > 80)
                return Results.BadRequest(new { error = "Enter a preset name of up to 80 characters." });
            if (request.Options.Validate() is { } error) return Results.BadRequest(new { error });
            lock (settings)
            {
                // Saving under an existing name replaces that preset.
                var index = settings.SliceOptionPresets.FindIndex(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
                if (index < 0 && settings.SliceOptionPresets.Count >= 50)
                    return Results.BadRequest(new { error = "You can save up to 50 presets." });
                var preset = new SliceOptionPreset(index < 0 ? Guid.NewGuid().ToString("N") : settings.SliceOptionPresets[index].Id,
                    name, request.Options);
                if (index < 0) settings.SliceOptionPresets.Add(preset);
                else settings.SliceOptionPresets[index] = preset;
                settings.Save();
                return Results.Ok(preset);
            }
        });
        routes.MapDelete("/option-presets/{id}", (string id, AppSettings settings) =>
        {
            lock (settings)
            {
                if (settings.SliceOptionPresets.RemoveAll(item => item.Id == id) == 0) return Results.NotFound();
                settings.Save();
                return Results.NoContent();
            }
        });

        routes.MapGet("/catalog", async (SlicerClient slicer, SliceImports imports, CancellationToken ct) =>
            await slicer.CatalogAsync(ct) is { } catalog ? Results.Ok(catalog.WithImports(imports.List()))
                : Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503));

        routes.MapGet("/imports", (SliceImports imports) => Results.Ok(imports.List()
            .Select(item => new { item.Id, item.Kind, item.Name, item.Base, item.Compatible, item.Imported })));
        routes.MapPost("/imports", async (HttpContext context, SlicerClient slicer, SliceImports imports, CancellationToken ct) =>
        {
            SetBodyLimit(context, 8 * 1024 * 1024);
            if (!context.Request.HasFormContentType) return Results.BadRequest(new { error = "Multipart form upload required." });
            var form = await context.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0 || Path.GetExtension(file.FileName).ToLowerInvariant() is not (".json" or ".zip"))
                return Results.BadRequest(new { error = "Choose a .json profile or a .zip with profiles exported from OrcaSlicer." });
            if (await slicer.InfoAsync(ct) == null)
                return Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);

            List<(string File, JsonElement? Profile, string? Error)> entries;
            try
            {
                await using var content = file.OpenReadStream();
                entries = SliceImports.ReadUpload(file.FileName, content);
            }
            catch (InvalidDataException ex) { return Results.BadRequest(new { error = ex.Message }); }

            var results = new List<object>();
            // Printers first: process and filament profiles in the same bundle can be made for them.
            foreach (var (name, read, readError) in entries.OrderBy(entry =>
                entry.Profile is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("printer_settings_id", out _) ? 0 : 1))
            {
                var profile = read is { } raw ? imports.Prepare(raw) : (JsonElement?)null;
                var (check, error) = profile is { } json ? await slicer.CheckImportAsync(json, ct) : (null, readError);
                var saved = check != null ? imports.Save(check, profile!.Value) : null;
                if (check != null && saved == null) error = $"You can import up to {SliceImports.MaxImports} profiles.";
                results.Add(new { file = name, name = saved?.Name, kind = saved?.Kind, ignored = check?.Ignored ?? [], error = saved == null ? error : null });
            }
            return Results.Ok(new { results });
        });
        routes.MapDelete("/imports/{id:guid}", (Guid id, SliceImports imports, AppSettings settings) =>
        {
            if (imports.Delete(id) is not { } removed) return Results.NotFound();
            // Printers stop offering the removed profile.
            lock (settings)
            {
                for (var index = 0; index < settings.Printers.Count; index++)
                {
                    if (settings.Printers[index].SliceProfiles is not { } selection) continue;
                    string[] Without(string[] names) => names.Where(name => name != removed.Name).ToArray();
                    var updated = removed.Kind switch
                    {
                        "machine" => selection with { Machines = Without(selection.Machines) },
                        "process" => selection with { Processes = Without(selection.Processes) },
                        _ => selection with { Filaments = Without(selection.Filaments) },
                    };
                    settings.Printers[index] = settings.Printers[index] with { SliceProfiles = SlicerCatalog.Normalize(updated, selection.Last) };
                }
                settings.Save();
            }
            return Results.NoContent();
        });

        routes.MapPut("/selection", async (SliceProfileSelection? request, SlicerClient slicer, SliceImports imports,
            AppSettings settings, CancellationToken ct) =>
        {
            var printer = settings.ActivePrinter;
            if (printer == null) return Results.Conflict(new { error = "No active printer." });
            if (request?.Machines == null || request.Processes == null || request.Filaments == null)
                return Results.BadRequest(new { error = "Expected machines, processes and filaments." });
            if (await slicer.CatalogAsync(ct) is not { } catalog)
                return Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);
            if (catalog.WithImports(imports.List()).Validate(request) is { } error) return Results.BadRequest(new { error });

            var selection = SlicerCatalog.Normalize(request, printer.SliceProfiles?.Last);
            lock (settings)
            {
                var index = settings.Printers.FindIndex(item => item.Id == printer.Id);
                if (index < 0) return Results.NotFound();
                settings.Printers[index] = settings.Printers[index] with { SliceProfiles = selection };
                settings.Save();
            }
            return Results.Ok(selection);
        });

        routes.MapGet("/profiles/default", async (SlicerClient slicer, CancellationToken ct) =>
        {
            var defaults = await ReadDefaultsAsync(slicer, ct);
            return defaults is { } settings ? Results.Ok(settings)
                : Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);
        });
        routes.MapGet("/profiles/{id:guid}", (Guid id, SliceProfiles profiles) =>
            profiles.Find(id) is { } preset ? Results.Ok(preset) : Results.NotFound());
        routes.MapPost("/profiles", (HttpContext context, SlicerClient slicer, SliceProfiles profiles, CancellationToken ct) =>
            SaveAsync(null, context, slicer, profiles, ct));
        routes.MapPut("/profiles/{id:guid}", (Guid id, HttpContext context, SlicerClient slicer, SliceProfiles profiles,
            CancellationToken ct) => SaveAsync(id, context, slicer, profiles, ct));
        routes.MapDelete("/profiles/{id:guid}", (Guid id, SliceProfiles profiles) =>
            profiles.Delete(id) ? Results.NoContent() : Results.NotFound());
    }

    private static bool IsProject(string name) =>
        name.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase) && !SlicerArchive.IsSliced(name);

    private static IResult TooLarge() => Results.Json(new { error = "The upload exceeds 100 MB." }, statusCode: 413);

    private static IResult InvalidProject(Exception error) => Results.BadRequest(new
    {
        error = error is InvalidDataException ? error.Message : "The 3MF project settings or plate information could not be read.",
    });

    private static string? ModelWarning(SliceProject project, PrinterProfile printer, PrinterState state)
    {
        if (string.IsNullOrWhiteSpace(project.PrinterModel) ||
            state.SlicerPrinterModel is not { } active ||
            !string.Equals(active.Host, printer.Host, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(active.Name))
            return null;

        static string Normalize(string value) =>
            string.Concat(value.Where(char.IsLetterOrDigit)).ToLowerInvariant().Replace("anycubic", "");

        var projectModel = Normalize(project.PrinterModel);
        return projectModel == Normalize(active.Name) || projectModel == Normalize(active.Id) ? null
            : $"The project targets {project.PrinterModel}, but the active printer is {active.Name}. Check that the selected settings match your printer.";
    }

    private static async Task<IResult> SaveAsync(Guid? id, HttpContext context, SlicerClient slicer,
        SliceProfiles profiles, CancellationToken ct)
    {
        SetBodyLimit(context, SlicerClient.MaxProfileBytes);
        if (!context.Request.HasJsonContentType()) return Results.BadRequest(new { error = "Expected JSON settings." });

        SaveSlicePreset? request;
        try { request = await context.Request.ReadFromJsonAsync<SaveSlicePreset>(ct); }
        catch (JsonException) { return Results.BadRequest(new { error = "The profile contains invalid JSON." }); }

        var name = request?.Name?.Trim();
        if (request == null || string.IsNullOrWhiteSpace(name) || name.Length > 80)
            return Results.BadRequest(new { error = "Enter a profile name of up to 80 characters." });

        var defaults = await ReadDefaultsAsync(slicer, ct);
        if (defaults == null) return Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);
        if (SliceProfiles.Validate(request.Settings, defaults.Value) is { } error)
            return Results.BadRequest(new { error });
        return profiles.Save(id, name, request.Settings) is { } preset ? Results.Ok(preset) : Results.NotFound();
    }

    private static async Task<JsonElement?> ReadDefaultsAsync(SlicerClient slicer, CancellationToken ct)
    {
        try { return await slicer.DefaultsAsync(ct); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static void RememberChoice(AppSettings settings, string printerId, SliceChoice choice)
    {
        lock (settings)
        {
            var index = settings.Printers.FindIndex(item => item.Id == printerId);
            if (index < 0 || settings.Printers[index].SliceProfiles is not { } selection || selection.Last == choice) return;
            settings.Printers[index] = settings.Printers[index] with { SliceProfiles = selection with { Last = choice } };
            settings.Save();
        }
    }

    private static void SetBodyLimit(HttpContext context, long maximum)
    {
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = maximum;
    }
}

internal record SaveOptionPreset(string? Name, SliceOptions? Options);
