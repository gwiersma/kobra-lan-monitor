using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace KobraLanMonitor;

/// <summary>
/// The part of Moonraker's API that OrcaSlicer's "Moonraker" printer agent (OrcaSlicer 2.5+,
/// src/slic3r/Utils/MoonrakerPrinterAgent.cpp) needs (#92): connect, sync the filament slots
/// ("lane_data", as the ACEPRO Klipper driver writes it), send to the queue and print.
///
/// Orca's flow, as read from its source:
/// - connect: GET /server/info (must succeed), GET /printer/objects/query?print_stats&… (optional),
///   then a /websocket status stream. Without a websocket it only retries in the background; the
///   connection still counts as made, so there is no websocket here.
/// - filament sync: GET /server/database/item?namespace=lane_data, one object per lane with
///   "lane" (0-based tool number), "material" and "color". It also probes ?mmu and ?box (Happy Hare,
///   Creality CFS); those get an empty status and Orca moves on.
/// - send: POST /server/files/upload (multipart root=gcodes, print=false, file).
/// - print: the same upload, then POST /printer/gcode/script {"script":"SDCARD_PRINT_FILE FILENAME=\"…\""}.
///
/// Everything takes the slicer key in X-Api-Key (Orca's "password" field), like the OctoPrint
/// upload: it can upload and put a job in line, nothing else. Other G-code (pause, cancel, …) is
/// refused.
/// </summary>
public static class Moonraker
{
    public sealed record OrcaLane(
        string Lane,
        string Material,
        string Color,
        [property: JsonPropertyName("filament_id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? FilamentId = null);

    /// <summary>Brands the lanes can name for OrcaSlicer's filament presets.</summary>
    public const string Anycubic = "anycubic", Generic = "generic";

    /// <summary>
    /// OrcaSlicer's filament_id of each Anycubic filament preset (resources/profiles/Anycubic, v2.5.3),
    /// by the material name the ACE reports. The id is the same for every Anycubic printer and nozzle.
    /// A lane with this id syncs to "Anycubic PETG" and so on; without it, Orca picks "Generic PETG".
    /// The printer can't tell the brand (it reports no RFID data for most spools), so it's a setting.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> AnycubicFilamentIds =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PLA"] = "OFmjN2bc",
            ["PLA+"] = "OFnmp6rt",
            ["PLA Matte"] = "OFIE3vOf",
            ["PLA Silk"] = "OFFwJWea",
            ["PLA High Speed"] = "OFjVOWfJ",
            ["PLA Glow"] = "OF5PtjTp",
            ["PLA Translucent"] = "OF7c9fln",
            ["PLA-CF"] = "OFZ0mR5b",
            ["PETG"] = "OFo6n2pB",
            ["PETG-CF"] = "OF9UJOGF",
            ["PET-CF"] = "OFRhCTUg",
            ["ABS"] = "OF223rZv",
            ["ASA"] = "OF0yFLkY",
            ["PA"] = "OFzS7zt4",
            ["PA6-CF"] = "OFQe7sAx",
            ["PAHT-CF"] = "OFaEuvNF",
            ["PC"] = "OFZtkHRq",
            ["PC-CF"] = "OFeIyhUx",
            ["PC-GF"] = "OFxJRuVF",
            ["PEBA"] = "OFjLAYgO",
            ["TPU"] = "OFML2aVd",
            ["PVA"] = "OFTkj6DR",
        };

    /// <summary>The Orca preset id for a slot's material, or null (Orca then picks a Generic preset).</summary>
    public static string? FilamentId(string material, string? brand)
    {
        if (string.Equals(brand, Generic, StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(material)) return null;
        var name = string.Join(' ', material.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.StartsWith("Anycubic ", StringComparison.OrdinalIgnoreCase)) name = name["Anycubic ".Length..];
        return AnycubicFilamentIds.TryGetValue(name, out var id) ? id : null;
    }

    /// <summary>The ACE slots as Orca lanes: lane n+1 for tool n = unit * 4 + slot. A slot that isn't
    /// ready has no material, which Orca shows as empty.</summary>
    public static Dictionary<string, OrcaLane> Lanes(IEnumerable<AceBox> boxes, string? brand = Anycubic)
    {
        var lanes = new SortedDictionary<int, OrcaLane>();
        foreach (var box in boxes)
            foreach (var slot in box.Slots ?? [])
            {
                var tool = box.Id * 4 + slot.Index;
                var material = slot.Usable ? slot.Type.Trim() : "";
                lanes[tool] = new OrcaLane(tool.ToString(), material, slot.ColorHex, FilamentId(material, brand));
            }
        return lanes.ToDictionary(l => $"lane{l.Key + 1}", l => l.Value);
    }

    /// <summary>The printer's state as Moonraker's print_stats.state.</summary>
    public static string PrintState(string? state) => state?.ToLowerInvariant() switch
    {
        "paused" or "pausing" => "paused",
        "stopped" or "stoped" or "canceled" or "cancelled" => "cancelled",
        "failed" => "error",
        var s when s != null && PrinterStates.FinishedOk.Contains(s) => "complete",
        var s when PrinterStates.IsBusy(s) => "printing",
        _ => "standby",
    };

    private static readonly Regex PrintFile = new(
        """^\s*SDCARD_PRINT_FILE\s+FILENAME=(?:"(?<name>[^"]+)"|(?<name>\S+))\s*$""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The file name when the script is exactly one SDCARD_PRINT_FILE command, else null.</summary>
    public static string? PrintFileName(string? script) =>
        script is not null && PrintFile.Match(script) is { Success: true } m ? m.Groups["name"].Value : null;
}

internal static class MoonrakerEndpoints
{
    private const string StartOptionsField = "kobra_start_options";
    private static readonly JsonSerializerOptions StartOptionsJson = new(JsonSerializerOptions.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static IResult Error(int code, string message) =>
        Results.Json(new { error = new { code, message } }, statusCode: code);

    internal static void MapMoonrakerEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();

        app.MapGet("/server/info", (PrinterState state) => Results.Json(new
        {
            result = new
            {
                klippy_connected = true,
                klippy_state = "ready",
                components = new[] { "database", "file_manager", StartOptionsField, "kobra_dry_during" },
                failed_components = Array.Empty<string>(),
                warnings = Array.Empty<string>(),
                moonraker_version = "v0.9.3-kobra-lan-monitor",
                api_version = new[] { 1, 5, 0 },
                api_version_string = "1.5.0",
                machine_name = appSettings.ActivePrinter?.Name ?? state.SlicerPrinterModel?.Name ?? "Kobra LAN Monitor",
                kobra_drying = new
                {
                    minMinutes = DryingPresets.MinMinutes,
                    maxMinutes = DryingPresets.MaxMinutes,
                    presets = DryingPresets.All.Select(p => new
                    {
                        p.Id, p.Name, minutes = p.Hours * 60, aceProTemp = p.TargetTemp,
                        ace2ProTemp = p.TemperatureFor(DryingPresets.Ace2ProMaxTemp),
                    }),
                },
            },
        }));

        // Only the objects Orca asks for at connect; anything else (mmu, box) is left out of the status,
        // which tells Orca that system isn't there.
        app.MapGet("/printer/objects/query", (HttpRequest req, PrinterState state, PrintQueueService queue, PlateCheckService plate) =>
        {
            var status = new Dictionary<string, object>();
            var asked = req.Query.Keys;
            if (asked.Contains("print_stats"))
                status["print_stats"] = new
                {
                    state = Moonraker.PrintState(state.State),
                    filename = state.Filename ?? "",
                    print_duration = state.ElapsedTimeSeconds ?? 0,
                    info = new { current_layer = state.CurrLayer, total_layer = state.TotalLayers },
                };
            if (asked.Contains("virtual_sdcard"))
                status["virtual_sdcard"] = new { progress = (state.Progress ?? 0) / 100.0, is_active = PrinterStates.IsBusy(state.State) };
            if (asked.Contains("extruder"))
                status["extruder"] = new { temperature = state.NozzleTemp ?? 0, target = state.NozzleTargetTemp ?? 0 };
            if (asked.Contains("heater_bed"))
                status["heater_bed"] = new { temperature = state.BedTemp ?? 0, target = state.BedTargetTemp ?? 0 };
            if (asked.Contains("fan"))
                status["fan"] = new { speed = (state.FanSpeedPct ?? 0) / 100.0 };
            if (asked.Contains("kobra_queue") && appSettings.ActivePrinter is { } printer)
            {
                var view = queue.View(includeAceWarnings: false);
                status["kobra_queue"] = new
                {
                    has_queued_jobs = view.Jobs.Any(job => job.Status == QueueJobStatus.Queued),
                    plate_block_reason = plate.QueueBlockReason(printer, view),
                };
            }
            return Results.Json(new { result = new { eventtime = Environment.TickCount64 / 1000.0, status } });
        });

        app.MapGet("/printer/objects/list", () =>
            Results.Json(new { result = new { objects = new[] { "print_stats", "virtual_sdcard", "extruder", "heater_bed", "fan" } } }));

        app.MapGet("/server/database/item", (string? @namespace, PrinterState state) =>
            @namespace == "lane_data"
                ? Results.Json(new { result = new { @namespace, key = (string?)null, value = Moonraker.Lanes(state.AceBoxes, appSettings.OrcaFilamentBrand) } },
                    JsonSerializerOptions.Web)
                : Error(404, $"Namespace '{@namespace}' not found"));

        // Orca only lists files to see whether the printer has storage.
        app.MapGet("/server/files/directory", () =>
            Results.Json(new { result = new { dirs = Array.Empty<object>(), files = Array.Empty<object>(), disk_usage = new { total = 1L << 34, used = 0L, free = 1L << 34 }, root_info = new { name = "gcodes", permissions = "rw" } } }));

        app.MapPost("/server/files/upload", async (HttpRequest req, PrintQueueService queue,
            PlateCheckService plate, ILoggerFactory lf, CancellationToken ct) =>
        {
            if (appSettings.ActivePrinter == null) return Error(409, "No active printer.");
            if (!req.HasFormContentType) return Error(400, "Multipart form upload required.");
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Error(400, "No file provided.");
            if (!PrintQueueService.IsAllowedFile(file.FileName)) return Error(415, "Only .gcode and .gcode.3mf files can be queued.");

            PrintStartOptions? startOptions = null;
            if (form.TryGetValue(StartOptionsField, out var options))
            {
                try { startOptions = JsonSerializer.Deserialize<PrintStartOptions>(options.ToString(), StartOptionsJson); }
                catch (JsonException) { return Error(400, "Invalid print start options."); }
                if (startOptions is { HasValidDrying: false })
                    return Error(400, "Choose a drying preset and a duration from 1 to 24 hours.");
            }

            // print=true puts it in line, otherwise on hold, like the OctoPrint upload. Orca sends
            // print=false and starts it with SDCARD_PRINT_FILE afterwards.
            var print = string.Equals(form["print"].ToString(), "true", StringComparison.OrdinalIgnoreCase);
            await using var stream = file.OpenReadStream();
            QueueJob? job;
            try { job = await queue.AddAsync(file.FileName, stream, ct, hold: !print, startOptions: startOptions); }
            catch (InvalidDataException ex) { return Error(400, ex.Message); }
            if (job == null) return Error(409, "No active printer.");
            var blockReason = print && appSettings.ActivePrinter is { } printer && printer.Id == job.PrinterId
                ? plate.QueueBlockReason(printer, queue.View(includeAceWarnings: false))
                : null;

            lf.CreateLogger("SlicerUpload").LogInformation("Moonraker upload {FileName} (print={Print})", job.FileName, print);
            return Results.Json(new
            {
                result = new
                {
                    item = new { path = job.FileName, root = "gcodes", size = job.SizeBytes, permissions = "rw" },
                    print_started = false,
                    print_queued = print,
                    kobra_queue_block_reason = blockReason,
                    action = "create_file",
                },
            }, statusCode: StatusCodes.Status201Created);
        });

        // Only "start this uploaded file", which releases the held job into the queue. The slicer key
        // can't control the printer, so every other command is refused.
        app.MapPost("/printer/gcode/script", async (HttpRequest req, PrintQueueService queue, ILoggerFactory lf) =>
        {
            string? script = req.Query["script"];
            if (string.IsNullOrEmpty(script) && req.HasJsonContentType())
            {
                try
                {
                    using var body = await JsonDocument.ParseAsync(req.Body);
                    if (body.RootElement.TryGetProperty("script", out var s) && s.ValueKind == JsonValueKind.String) script = s.GetString();
                }
                catch (JsonException) { return Error(400, "Invalid JSON."); }
            }
            if (Moonraker.PrintFileName(script) is not { } name)
                return Error(400, "Only SDCARD_PRINT_FILE is accepted: this key can upload and queue, not control the printer.");

            var job = queue.View().Jobs
                .Where(j => j.Status == QueueJobStatus.Held && j.FileName == name)
                .OrderByDescending(j => j.AddedAt).FirstOrDefault();
            if (job == null || !queue.Release(job.Id)) return Error(404, $"No uploaded job named '{name}' is waiting.");

            lf.CreateLogger("SlicerUpload").LogInformation("Moonraker print {FileName}: queued", name);
            return Results.Json(new { result = "ok" });
        });
    }
}
