using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

namespace KobraLanMonitor;

internal static class SlicerEndpoints
{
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
                profiles = info == null ? [] : profiles.List().Select(preset => new { preset.Id, preset.Name }).ToArray(),
            });
        });

        routes.MapPost("/jobs", async (HttpContext context, SlicerClient slicer, SliceJobs jobs,
            SliceProfiles profiles, AppSettings settings, CancellationToken ct) =>
        {
            var printer = settings.ActivePrinter;
            if (printer == null) return Results.Conflict(new { error = "No active printer." });
            if (await slicer.InfoAsync(ct) == null)
                return Results.Json(new { error = "The slicer is unavailable." }, statusCode: 503);

            SetBodyLimit(context, SlicerClient.MaxModelBytes + 64 * 1024);
            var request = context.Request;
            if (!request.HasFormContentType) return Results.BadRequest(new { error = "Multipart form upload required." });
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0 || !Path.GetExtension(file.FileName).Equals(".stl", StringComparison.OrdinalIgnoreCase))
                return Results.BadRequest(new { error = "Choose a non-empty .stl file." });
            if (file.Length > SlicerClient.MaxModelBytes)
                return Results.Json(new { error = "The STL exceeds 100 MB." }, statusCode: 413);

            SlicePreset? preset = null;
            if (form.TryGetValue("profile", out var value) && !string.IsNullOrEmpty(value))
            {
                if (!Guid.TryParse(value, out var id) || (preset = profiles.Find(id)) == null)
                    return Results.BadRequest(new { error = "The selected profile no longer exists." });
            }

            await using var model = file.OpenReadStream();
            var job = await jobs.SubmitAsync(printer, file.FileName, model, preset?.Settings, ct);
            return job == null ? Results.Conflict(new { error = "The slice queue is full. Try again shortly." })
                : Results.Json(job, statusCode: 202);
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

    private static void SetBodyLimit(HttpContext context, long maximum)
    {
        var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = maximum;
    }
}
