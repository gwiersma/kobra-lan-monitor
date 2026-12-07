using KobraLanMonitor;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using System.Security.Claims;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

var httpPort = builder.Configuration.GetValue<int?>("HttpPort") ?? 8899;
builder.WebHost.UseUrls($"http://0.0.0.0:{httpPort}");

var appSettings = AppSettings.Load();
builder.Services.AddSingleton(appSettings);
builder.Services.AddSingleton<PrinterState>();
builder.Services.AddSingleton<MqttMonitorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttMonitorService>());
builder.Services.AddSingleton<PrintQueueService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PrintQueueService>());
builder.Services.AddSingleton<SlicerClient>();
builder.Services.AddSingleton(new SliceProfiles(AppSettings.DataDirectory));
builder.Services.AddSingleton(new SliceImports(AppSettings.DataDirectory));
builder.Services.AddSingleton<SliceJobs>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SliceJobs>());
builder.Services.AddSingleton<HomeAssistantMqttService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HomeAssistantMqttService>());

// G-code files easily exceed the default 30 MB request / 128 MB multipart limits.
const long MaxUploadBytes = 2L * 1024 * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxUploadBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<SlicerToken>();
builder.Services.AddTransient<SlicerTokenHandler>();
builder.Services.AddHttpClient(nameof(SlicerClient)).AddHttpMessageHandler<SlicerTokenHandler>().RemoveAllLoggers();
builder.AddKobraAuth();

var app = builder.Build();
// Write the slicer token file (Compose) at start, so the sidecar has it before the first request.
_ = app.Services.GetRequiredService<SlicerToken>().Value;

// Slicers, Home Assistant and other machines authenticate with keys/tokens, never the browser
// cookie; see ApiAuth for which credential each path takes.
app.Use((context, next) => ApiAuth.Middleware(context, () => next(context), appSettings));

// Browser login (local form, HTTP Basic, OIDC or none), see AuthSetup / AuthGate.
app.UseKobraAuth();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapKobraAuthEndpoints();
app.MapSlicerEndpoints();

// Multi-printer support (14/09/2026): most people have exactly one Anycubic printer, but plenty
// have more (an ACE-equipped machine alongside an older one, or just more than one on the same
// network). Only one printer is ever actively monitored at a time -- switching tears down the old
// MQTT connection and brings up a new one, rather than juggling several live sessions at once.
// NetworkCameraPassword is included here (not just on the active printer) so the edit form can
// be pre-filled without a "blank the password by editing anything else" footgun -- this app is
// self-hosted/local-only, same trust boundary as Kobra Time Lapse storing its own camera
// password in plaintext settings.json, not a public multi-tenant service.
app.MapGet("/api/printers", () => Results.Json(
    appSettings.Printers.Select(p => new
    {
        p.Id, p.Name, p.Host, p.NetworkCameraHost, p.NetworkCameraUsername, p.NetworkCameraPassword, p.NetworkCameraRtspPath,
        p.HasNetworkCamera, p.EffectiveCameraSource, p.CameraRotationDeg,
        active = p.Id == appSettings.ActivePrinterId
    })));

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

app.MapDelete("/api/printers/{id}", (string id, PrinterState state, MqttMonitorService mqtt) =>
{
    if (appSettings.Printers.Count <= 1)
        return Results.BadRequest(new { error = "Can't remove your only printer -- add another first." });

    var removed = appSettings.Printers.RemoveAll(p => p.Id == id) > 0;
    if (!removed) return Results.NotFound(new { error = "No such printer." });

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

app.MapGet("/api/stream.mjpg", (HttpContext ctx, MqttMonitorService mqtt, ILoggerFactory lf) =>
    CameraStreamHandler.StreamAsync(ctx, appSettings, builder.Configuration, mqtt, lf.CreateLogger("CameraStream")));

app.MapPost("/api/camera/stop", async (MqttMonitorService mqtt, CancellationToken ct) =>
{
    var sent = await mqtt.SendVideoCaptureControlAsync(false, ct);
    return sent
        ? Results.Ok(new { ok = true })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

app.MapPost("/api/print/stop", async (MqttMonitorService mqtt, CancellationToken ct) =>
{
    var sent = await mqtt.SendPrintCommandAsync("stop", ct);
    return sent
        ? Results.Ok(new { ok = true })
        : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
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

app.MapPost("/api/drying", async (DryingRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
{
    var targetTemp = req.TargetTemp ?? 50;
    var durationMinutes = req.DurationMinutes ?? 480;
    if (req.On && (targetTemp is < 35 or > 55 || durationMinutes is < 60 or > 1440))
        return Results.BadRequest(new { error = "Choose 35–55 °C and a drying time from 1 to 24 hours." });

    if (state.ResolveAceBoxId(req.BoxId) is not int boxId)
        return Results.BadRequest(new { error = "The selected ACE was not detected." });

    var sent = await mqtt.SendDryingControlAsync(boxId, req.On, targetTemp, durationMinutes, ct);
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

    var thumbBase64 = details.TryGetProperty("png_image", out var png) && png.ValueKind == JsonValueKind.String
        ? png.GetString()
        : details.TryGetProperty("thumbnail", out var thumb) && thumb.ValueKind == JsonValueKind.String ? thumb.GetString() : null;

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

// --- Print queue (active printer) ---

app.MapGet("/api/queue", (PrintQueueService queue) => Results.Json(queue.View()));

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
            remaining = slot.RemainingPercent,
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
    return queue.SetStartOptions(id, request) ? Results.NoContent() : Results.Conflict(new { error = "The job changed. Try again." });
});

app.MapPut("/api/printer/start-options", (PrintStartOptions? request) =>
{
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
        ? Results.Ok(new { bounds = index.Bounds, layers = index.Layers.Select(layer => new { z = layer.Z, segments = layer.Segments }) })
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

app.MapPost("/api/queue/pause", (PrintQueueService queue) =>
    queue.SetPaused(true) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));

app.MapPost("/api/queue/clear", (PrintQueueService queue) => Results.Ok(new { removed = queue.ClearPending() }));

app.MapPost("/api/queue/resume", (PrintQueueService queue) =>
    queue.SetPaused(false) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));

app.MapPost("/api/queue/plate-cleared", (PrintQueueService queue) => queue.ConfirmPlateClear()
    ? Results.Ok(new { ok = true })
    : Results.Conflict(new { error = "the printer is busy or not connected" }));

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

app.Run();


record HomeAssistantRequest(bool Enabled, string? Host, int Port, string? Username, string? Password, bool ClearPassword,
    bool UseTls, string? DiscoveryPrefix, string? BaseTopic);
record AddPrinterRequest(
    string Name,
    string Host,
    string? NetworkCameraHost = null,
    string? NetworkCameraUsername = null,
    string? NetworkCameraPassword = null,
    string? NetworkCameraRtspPath = null);
record CameraSourceRequest(string Source); // "network" or "onboard"
record CameraRotationRequest(int RotationDeg); // 0, 90, 180 or 270 clockwise
record DeleteFileRequest(string Target, string? Path, string FileName);
record StartPrintRequest(string FileName, string? Path);
record MoveJobRequest(string Direction);
record SetCopiesRequest(int Copies);
record LightRequest(bool On, int? Brightness, int? LightType);
record DryingRequest(bool On, int? TargetTemp, int? DurationMinutes, int? BoxId);
record FeedFilamentRequest(int? BoxId, int SlotIndex);
record PrintSettingsRequest(int? TargetNozzleTemp, int? TargetHotbedTemp, int? FanSpeedPct, int? PrintSpeedMode);

internal record SlotMappingRequest(List<SlotAssignment>? Assignments);
