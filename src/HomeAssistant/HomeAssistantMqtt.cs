using System.Text.Json;
using System.Text.Json.Nodes;
using MQTTnet;
using MQTTnet.Protocol;

namespace Kobracharmer;

/// <summary>Connection to the user's own MQTT broker (e.g. Home Assistant's Mosquitto add-on).
/// This is a second MQTT connection, separate from the mTLS one to the printer.</summary>
public class HomeAssistantSettings
{
    public bool Enabled { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; } = 1883;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool UseTls { get; set; }
    public string DiscoveryPrefix { get; set; } = "homeassistant";
    public string BaseTopic { get; set; } = "kobracharmer";

    /// <summary>The saved settings with HomeAssistant__* environment variables on top.</summary>
    public static (HomeAssistantSettings Settings, IReadOnlySet<string> FromEnvironment) Resolve(HomeAssistantSettings saved, IConfiguration config)
    {
        var env = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? Get(string key)
        {
            var v = config[$"HomeAssistant:{key}"];
            if (string.IsNullOrWhiteSpace(v)) return null;
            env.Add(key);
            return v.Trim();
        }
        var r = new HomeAssistantSettings
        {
            Enabled = bool.TryParse(Get("Enabled"), out var e) ? e : saved.Enabled,
            Host = Get("Host") ?? saved.Host,
            Port = int.TryParse(Get("Port"), out var p) && p is > 0 and < 65536 ? p : saved.Port,
            Username = Get("Username") ?? saved.Username,
            Password = Get("Password") ?? saved.Password,
            UseTls = bool.TryParse(Get("UseTls"), out var t) ? t : saved.UseTls,
            DiscoveryPrefix = Get("DiscoveryPrefix") ?? saved.DiscoveryPrefix,
            BaseTopic = Get("BaseTopic") ?? saved.BaseTopic,
        };
        return (r, env);
    }
}

/// <summary>
/// Builds the Home Assistant MQTT Discovery configs and handles commands. Pure: no MQTT here.
/// Topics (base = BaseTopic, default "kobracharmer"):
/// - {base}/status: "online"/"offline" for the app itself (retained, LWT)
/// - {base}/{printerId}/availability: "online" while that printer is the active, connected one
/// - {base}/{printerId}/state: JSON, the same shape as GET /api/v1/status (retained)
/// - {base}/{printerId}/statistics: JSON, the same shape as GET /api/statistics (retained, every printer)
/// - {base}/{printerId}/cmd/{pause|resume|stop|plate_cleared|light}: commands from HA
/// </summary>
public static class HaDiscovery
{
    public const string Online = "online";
    public const string Offline = "offline";

    public static string AppStatusTopic(HomeAssistantSettings s) => $"{s.BaseTopic}/status";
    public static string AvailabilityTopic(HomeAssistantSettings s, string printerId) => $"{s.BaseTopic}/{printerId}/availability";
    public static string StateTopic(HomeAssistantSettings s, string printerId) => $"{s.BaseTopic}/{printerId}/state";
    public static string CommandTopic(HomeAssistantSettings s, string printerId, string command) => $"{s.BaseTopic}/{printerId}/cmd/{command}";
    public static string CommandSubscription(HomeAssistantSettings s) => $"{s.BaseTopic}/+/cmd/+";
    public static string PreviewTopic(HomeAssistantSettings s, string printerId) => $"{s.BaseTopic}/{printerId}/preview";
    public static string StatisticsTopic(HomeAssistantSettings s, string printerId) => $"{s.BaseTopic}/{printerId}/statistics";
    /// <summary>The camera check of the plate, its calibration and the move step size.</summary>
    public static string ControlsTopic(HomeAssistantSettings s, string printerId) => $"{s.BaseTopic}/{printerId}/controls";

    private record Entity(string Component, string Key, string Name, JsonObject Config, bool Statistics = false, bool Controls = false);

    /// <summary>Move step sizes in mm, as on the dashboard.</summary>
    public static readonly int[] MoveSteps = [1, 5, 10];

    private static JsonObject Sensor(string template, string? unit = null, string? deviceClass = null, string? stateClass = null, string? icon = null)
    {
        var o = new JsonObject { ["value_template"] = template };
        if (unit != null) o["unit_of_measurement"] = unit;
        if (deviceClass != null) o["device_class"] = deviceClass;
        if (stateClass != null) o["state_class"] = stateClass;
        if (icon != null) o["icon"] = icon;
        return o;
    }

    private static JsonObject Binary(string template, string? deviceClass = null, string? icon = null, string before = "")
    {
        var o = new JsonObject { ["value_template"] = before + "{{ 'ON' if " + template + " else 'OFF' }}" };
        if (deviceClass != null) o["device_class"] = deviceClass;
        if (icon != null) o["icon"] = icon;
        return o;
    }

    private static IEnumerable<Entity> Entities(string currency = "EUR")
    {
        // Values that can be null use "| default(none)"-style templates so HA shows "unknown".
        yield return new("sensor", "state", "Status", Sensor("{{ value_json.state if value_json.state is not none else 'unknown' }}", icon: "mdi:printer-3d"));
        yield return new("sensor", "progress", "Progress", Sensor("{{ value_json.progress }}", "%", stateClass: "measurement", icon: "mdi:progress-clock"));
        yield return new("sensor", "layer", "Current layer", Sensor("{{ value_json.layer }}", icon: "mdi:layers"));
        yield return new("sensor", "total_layers", "Total layers", Sensor("{{ value_json.totalLayers }}", icon: "mdi:layers-triple"));
        yield return new("sensor", "remaining", "Time remaining", Sensor("{{ value_json.remainingSeconds }}", "s", "duration"));
        yield return new("sensor", "elapsed", "Time elapsed", Sensor("{{ value_json.elapsedSeconds }}", "s", "duration"));
        yield return new("sensor", "file", "File", Sensor("{{ value_json.fileName or '' }}", icon: "mdi:file"));
        yield return new("sensor", "nozzle_temp", "Nozzle temperature", Sensor("{{ value_json.nozzleTemp }}", "°C", "temperature", "measurement"));
        yield return new("sensor", "nozzle_target", "Nozzle target", Sensor("{{ value_json.nozzleTarget }}", "°C", "temperature"));
        yield return new("sensor", "bed_temp", "Bed temperature", Sensor("{{ value_json.bedTemp }}", "°C", "temperature", "measurement"));
        yield return new("sensor", "bed_target", "Bed target", Sensor("{{ value_json.bedTarget }}", "°C", "temperature"));
        yield return new("sensor", "fan", "Fan speed", Sensor("{{ value_json.fanPercent }}", "%", icon: "mdi:fan"));
        yield return new("sensor", "queue_waiting", "Queue waiting", Sensor("{{ value_json.queue.waiting }}", stateClass: "measurement", icon: "mdi:tray-full"));
        yield return new("sensor", "queue_next", "Next in queue", Sensor("{{ value_json.queue.nextJob or '' }}", icon: "mdi:tray-arrow-up"));

        // Connectivity reads the app's own view, so it stays available when the printer is offline.
        yield return new("binary_sensor", "connected", "Printer connected", Binary("value_json.connected", "connectivity"));
        yield return new("binary_sensor", "printing", "Printing", Binary("value_json.printing", "running"));
        yield return new("binary_sensor", "queue_paused", "Queue paused", Binary("value_json.queue.paused", icon: "mdi:pause-circle"));
        yield return new("binary_sensor", "plate_clear", "Plate clear", Binary("value_json.queue.plateClear", icon: "mdi:checkbox-blank-outline"));
        yield return new("binary_sensor", "plate_needs_clearing", "Plate needs clearing", Binary("value_json.queue.waitingForPlate", "problem"));

        var shortage = Binary("value_json.queue.filamentShortage", "problem");
        shortage["json_attributes_template"] = "{{ {'message': value_json.queue.filamentShortage} | tojson }}";
        yield return new("binary_sensor", "filament_short", "Not enough filament", shortage);

        yield return new("button", "pause", "Pause print", new JsonObject { ["icon"] = "mdi:pause" });
        yield return new("button", "resume", "Resume print", new JsonObject { ["icon"] = "mdi:play" });
        yield return new("button", "stop", "Stop print", new JsonObject { ["icon"] = "mdi:stop" });
        yield return new("button", "plate_cleared", "Plate is clear", new JsonObject { ["icon"] = "mdi:check-circle" });

        yield return new("switch", "light", "Light", new JsonObject
        {
            ["value_template"] = "{{ 'ON' if value_json.lightOn else 'OFF' }}",
            ["icon"] = "mdi:lightbulb",
        });

        // "None" makes HA show the select as unknown instead of logging an invalid option.
        yield return new("select", "speed_mode", "Print speed", new JsonObject
        {
            ["value_template"] = "{{ {1: 'Silent', 2: 'Standard', 3: 'Sport'}.get(value_json.speedMode) }}",
            ["options"] = new JsonArray("Silent", "Standard", "Sport"),
            ["icon"] = "mdi:speedometer",
        });

        foreach (var entity in AceEntities(null)) yield return entity;
        // The thumbnail of the file being (or last) printed, as raw PNG on its own topic.
        yield return new("image", "preview", "Print preview", new JsonObject { ["content_type"] = "image/png" });

        // Print statistics (#115), on their own topic: they keep their value while the printer is off.
        yield return new("sensor", "print_count", "Prints", Sensor("{{ value_json.prints }}", stateClass: "total_increasing", icon: "mdi:counter"), true);
        yield return new("sensor", "print_count_failed", "Failed prints", Sensor("{{ value_json.printsFailed }}", stateClass: "total_increasing", icon: "mdi:alert-circle-outline"), true);
        yield return new("sensor", "print_time_total", "Total print time", Sensor("{{ (value_json.printSeconds / 3600) | round(2) }}", "h", "duration", "total_increasing"), true);
        yield return new("sensor", "filament_used_total", "Filament used", Sensor("{{ value_json.filamentGrams | round(1) }}", "g", "weight", "total_increasing"), true);
        yield return new("sensor", "filament_cost_total", "Filament cost", Sensor("{{ value_json.filamentCost | round(2) }}", currency, "monetary", "total"), true);
        yield return new("sensor", "nozzle_filament_total", "Filament through nozzle", Sensor("{{ value_json.nozzleGrams | round(1) }}", "g", "weight", "total_increasing", "mdi:printer-3d-nozzle"), true);
        yield return new("sensor", "nozzle_abrasive_filament", "Abrasive filament through nozzle", Sensor("{{ value_json.nozzleAbrasiveGrams | round(1) }}", "g", "weight", "total_increasing", "mdi:printer-3d-nozzle-alert"), true);
        yield return new("button", "nozzle_replaced", "Nozzle replaced", new JsonObject { ["icon"] = "mdi:printer-3d-nozzle" });

        // Manual movement, as on the dashboard: the step size applies to the move buttons.
        yield return new("select", "move_step", "Move step", new JsonObject
        {
            ["value_template"] = "{{ value_json.moveStep }} mm",
            ["options"] = new JsonArray([.. MoveSteps.Select(step => (JsonNode)$"{step} mm")]),
            ["icon"] = "mdi:ruler",
        }, Controls: true);
        foreach (var (axis, icon) in new[] { ("x", "mdi:arrow-left-right"), ("y", "mdi:arrow-up-down") })
        {
            yield return new("button", $"move_{axis}_minus", $"Move {axis.ToUpperInvariant()}−", new JsonObject { ["icon"] = icon });
            yield return new("button", $"move_{axis}_plus", $"Move {axis.ToUpperInvariant()}+", new JsonObject { ["icon"] = icon });
        }
        // The plate moves, not the nozzle: Z− raises it, Z+ lowers it.
        yield return new("button", "move_z_minus", "Move plate up (Z−)", new JsonObject { ["icon"] = "mdi:arrow-up-bold" });
        yield return new("button", "move_z_plus", "Move plate down (Z+)", new JsonObject { ["icon"] = "mdi:arrow-down-bold" });
        yield return new("button", "home_all", "Home X, Y and Z", new JsonObject { ["icon"] = "mdi:home" });

        // Camera check of the plate and its calibration.
        yield return new("sensor", "plate_camera", "Plate camera", new JsonObject
        {
            ["value_template"] = "{{ value_json.check if value_json.check else none }}",
            ["json_attributes_template"] = "{{ {'changed_percent': value_json.changedPercent, 'checked_at': value_json.checkedAt, 'message': value_json.message} | tojson }}",
            ["icon"] = "mdi:camera",
        }, Controls: true);
        yield return new("button", "plate_check", "Check plate with camera", new JsonObject { ["icon"] = "mdi:camera-outline" });
        yield return new("sensor", "plate_calibration", "Plate camera calibration", new JsonObject
        {
            ["value_template"] = "{{ value_json.calibration }}",
            ["json_attributes_template"] = "{{ {'phase': value_json.calibrationPhase, 'z': value_json.calibrationZ, 'pictures': value_json.calibrationPictures, 'calibrated_at': value_json.calibratedAt, 'min_z': value_json.minZ, 'max_z': value_json.maxZ, 'error': value_json.calibrationError} | tojson }}",
            ["icon"] = "mdi:camera-iris",
            ["entity_category"] = "diagnostic",
        }, Controls: true);
        // Moves the plate over its whole height: off until enabled in HA, so it is never pressed by accident.
        yield return new("button", "plate_calibrate", "Calibrate plate camera (plate and space around it empty)", new JsonObject
        {
            ["icon"] = "mdi:camera-iris",
            ["entity_category"] = "config",
            ["enabled_by_default"] = false,
        });
        yield return new("button", "plate_calibrate_stop", "Stop plate camera calibration", new JsonObject
        {
            ["icon"] = "mdi:stop-circle-outline",
            ["entity_category"] = "config",
        });
    }

    /// <summary>The entities of one ACE: the first (null), or the one with this number from "moreAces". Without
    /// that ACE everything reads "unknown".</summary>
    private static IEnumerable<Entity> AceEntities(int? number)
    {
        var key = number == null ? "ace" : $"ace_{number}";
        var name = number == null ? "ACE" : $"ACE {number}";
        var ace = number == null ? "value_json.ace" : "a";
        var find = number == null ? "" : $"{{% set a = (value_json.moreAces or []) | selectattr('number', 'eq', {number}) | first %}}";
        yield return new("sensor", $"{key}_temp", $"{name} temperature", Sensor(find + $"{{{{ {ace}.temp if {ace} else none }}}}", "°C", "temperature", "measurement"));
        yield return new("sensor", $"{key}_humidity", $"{name} humidity", Sensor(find + $"{{{{ {ace}.humidity if {ace} else none }}}}", "%", "humidity", "measurement"));
        yield return new("sensor", $"{key}_loaded_slot", $"{name} active slot", Sensor(find + $"{{{{ {ace}.loadedSlot if {ace} else none }}}}", icon: "mdi:printer-3d-nozzle"));
        for (var n = 1; n <= AceSlots; n++)
        {
            var slot = find + $"{{% set s = ({ace}.slots if {ace} else []) | selectattr('slot', 'eq', {n}) | first %}}";
            var config = Sensor(slot + "{{ (s.type or 'empty') if s else none }}", icon: "mdi:printer-3d-nozzle-outline");
            config["json_attributes_template"] = slot
                + "{{ {'color': s.color, 'remaining_percent': s.remainingPercent, 'remaining_grams': s.remainingGrams, 'ready': s.ready} | tojson if s else '{}' }}";
            yield return new("sensor", $"{key}_slot_{n}", $"{name} slot {n}", config);
            yield return new("sensor", $"{key}_slot_{n}_remaining", $"{name} slot {n} remaining",
                Sensor(slot + "{{ s.remainingPercent if s and s.remainingPercent is not none else none }}", "%",
                    stateClass: "measurement", icon: "mdi:printer-3d-nozzle-outline"));
        }
        yield return new("binary_sensor", $"{key}_auto_feed", $"{name} run-out refill", Binary($"{ace} and {ace}.autoFeed", icon: "mdi:swap-horizontal", before: find));
        yield return new("binary_sensor", $"{key}_drying", $"{name} drying", Binary($"{ace} and {ace}.drying", "running", before: find));
        yield return new("sensor", $"{key}_dry_target", $"{name} drying temperature", Sensor(find + $"{{{{ {ace}.dryingTargetTemp if {ace} and {ace}.drying else none }}}}", "°C", "temperature"));
        yield return new("sensor", $"{key}_dry_remaining", $"{name} drying remaining", Sensor(find + $"{{{{ {ace}.dryingRemainingMinutes if {ace} and {ace}.drying else none }}}}", "min", "duration"));
        yield return new("sensor", $"{key}_dry_preset", $"{name} drying preset", Sensor(find + $"{{{{ ({ace}.dryingPreset or 'default') if {ace} else none }}}}", icon: "mdi:fan"));
        yield return new("button", $"{key}_dry_start", number == null ? "Start drying" : $"{name} start drying", new JsonObject { ["icon"] = "mdi:fan" });
        yield return new("button", $"{key}_dry_stop", number == null ? "Stop drying" : $"{name} stop drying", new JsonObject { ["icon"] = "mdi:fan-off" });
    }

    /// <summary>The highest ACE number whose entities are cleared with a printer.</summary>
    private const int MaxAces = 8;

    /// <summary>Slots per ACE unit (ACE Pro: 4).</summary>
    public const int AceSlots = 4;

    /// <summary>Drying settings when no loaded material has a preset: the same as the web UI's defaults.</summary>
    public const int DefaultDryingTemp = DryingPresets.DefaultTemp, DefaultDryingMinutes = DryingPresets.DefaultMinutes;

    /// <summary>Keys of entities whose state only means something while the printer is connected.</summary>
    private static readonly HashSet<string> NeedsPrinter = ["state", "progress", "layer", "total_layers", "remaining", "elapsed", "file",
        "nozzle_temp", "nozzle_target", "bed_temp", "bed_target", "fan", "printing", "pause", "resume", "stop", "light",
        "speed_mode",
        "move_x_minus", "move_x_plus", "move_y_minus", "move_y_plus", "move_z_minus", "move_z_plus", "home_all",
        "plate_check", "plate_calibrate"];

    /// <summary>All discovery messages (topic, JSON payload) for one printer profile.</summary>
    public static IEnumerable<(string Topic, string Payload)> Configs(HomeAssistantSettings s, PrinterProfile printer, string? firmware,
        string currency = "EUR", IEnumerable<int>? moreAces = null)
    {
        var nodeId = "kobra_" + printer.Id;
        var device = new JsonObject
        {
            ["identifiers"] = new JsonArray(nodeId),
            ["name"] = printer.Name,
            ["manufacturer"] = "Anycubic",
            ["model"] = "Kobra (LAN)",
        };
        if (firmware != null) device["sw_version"] = firmware;

        foreach (var e in Entities(currency).Concat((moreAces ?? []).SelectMany(number => AceEntities(number))))
        {
            var c = (JsonObject)e.Config.DeepClone();
            c["name"] = e.Name;
            c["unique_id"] = $"{nodeId}_{e.Key}";
            c["object_id"] = $"{Slug(printer.Name)}_{e.Key}";
            c["device"] = device.DeepClone();
            c["origin"] = new JsonObject { ["name"] = "Kobracharmer", ["url"] = "https://github.com/gwiersma/kobracharmer" };

            var availability = new JsonArray(new JsonObject { ["topic"] = AppStatusTopic(s) });
            if (NeedsPrinter.Contains(e.Key) || e.Key.StartsWith("ace_", StringComparison.Ordinal)) availability.Add(new JsonObject { ["topic"] = AvailabilityTopic(s, printer.Id) });
            c["availability"] = availability;
            c["availability_mode"] = "all";

            if (e.Component == "image") c["image_topic"] = PreviewTopic(s, printer.Id);
            else if (e.Statistics) c["state_topic"] = StatisticsTopic(s, printer.Id);
            else if (e.Controls) c["state_topic"] = ControlsTopic(s, printer.Id);
            else if (e.Component != "button") c["state_topic"] = StateTopic(s, printer.Id);
            // HA ignores json_attributes_template without a topic to apply it to.
            if (c.ContainsKey("json_attributes_template"))
                c["json_attributes_topic"] = e.Controls ? ControlsTopic(s, printer.Id) : StateTopic(s, printer.Id);
            if (e.Component is "button" or "switch" or "select")
            {
                c["command_topic"] = CommandTopic(s, printer.Id, e.Key);
                if (e.Component == "button") c["payload_press"] = "PRESS";
            }
            yield return ($"{s.DiscoveryPrefix}/{e.Component}/{nodeId}/{e.Key}/config", c.ToJsonString());
        }
    }

    /// <summary>Empty retained configs: removes a printer's entities from HA (e.g. printer deleted).</summary>
    public static IEnumerable<string> ConfigTopics(HomeAssistantSettings s, string printerId) =>
        Entities().Concat(Enumerable.Range(1, MaxAces).SelectMany(number => AceEntities(number)))
            .Select(e => $"{s.DiscoveryPrefix}/{e.Component}/kobra_{printerId}/{e.Key}/config");

    /// <summary>The ACE a drying command is for ("ace_2_dry_start"), or null for the first one.</summary>
    public static int? AceNumber(string topic) =>
        System.Text.RegularExpressions.Regex.Match(topic, @"/cmd/ace_(\d)_dry_(start|stop)$") is { Success: true } match
            ? int.Parse(match.Groups[1].Value) : null;

    public enum CommandKind
    {
        None, Pause, Resume, Stop, PlateCleared, LightOn, LightOff, SpeedSilent, SpeedStandard, SpeedSport, DryStart, DryStop, NozzleReplaced,
        MoveXMinus, MoveXPlus, MoveYMinus, MoveYPlus, MoveZMinus, MoveZPlus, HomeAll, MoveStep1, MoveStep5, MoveStep10,
        PlateCheck, PlateCalibrate, PlateCalibrateStop,
    }

    /// <summary>Axis and direction of a move command.</summary>
    public static (string Axis, int Direction)? Move(CommandKind kind) => kind switch
    {
        CommandKind.MoveXMinus => ("x", -1),
        CommandKind.MoveXPlus => ("x", 1),
        CommandKind.MoveYMinus => ("y", -1),
        CommandKind.MoveYPlus => ("y", 1),
        CommandKind.MoveZMinus => ("z", -1),
        CommandKind.MoveZPlus => ("z", 1),
        _ => null,
    };

    /// <summary>Parses a command message; the printer id must be a known profile.</summary>
    public static (string PrinterId, CommandKind Kind) ParseCommand(HomeAssistantSettings s, string topic, string payload)
    {
        var prefix = s.BaseTopic + "/";
        if (!topic.StartsWith(prefix, StringComparison.Ordinal)) return ("", CommandKind.None);
        var parts = topic[prefix.Length..].Split('/');
        if (parts.Length != 3 || parts[1] != "cmd") return ("", CommandKind.None);
        var kind = (AceNumber(topic) is { } number ? parts[2].Replace($"ace_{number}_", "ace_") : parts[2]) switch
        {
            "pause" => CommandKind.Pause,
            "resume" => CommandKind.Resume,
            "stop" => CommandKind.Stop,
            "plate_cleared" => CommandKind.PlateCleared,
            "light" => payload.Trim().ToUpperInvariant() switch { "ON" => CommandKind.LightOn, "OFF" => CommandKind.LightOff, _ => CommandKind.None },
            "speed_mode" => payload.Trim().ToUpperInvariant() switch
            {
                "SILENT" => CommandKind.SpeedSilent,
                "STANDARD" => CommandKind.SpeedStandard,
                "SPORT" => CommandKind.SpeedSport,
                _ => CommandKind.None,
            },
            "ace_dry_start" => CommandKind.DryStart,
            "ace_dry_stop" => CommandKind.DryStop,
            "nozzle_replaced" => CommandKind.NozzleReplaced,
            "move_x_minus" => CommandKind.MoveXMinus,
            "move_x_plus" => CommandKind.MoveXPlus,
            "move_y_minus" => CommandKind.MoveYMinus,
            "move_y_plus" => CommandKind.MoveYPlus,
            "move_z_minus" => CommandKind.MoveZMinus,
            "move_z_plus" => CommandKind.MoveZPlus,
            "home_all" => CommandKind.HomeAll,
            "move_step" => payload.Trim() switch
            {
                "1 mm" => CommandKind.MoveStep1,
                "5 mm" => CommandKind.MoveStep5,
                "10 mm" => CommandKind.MoveStep10,
                _ => CommandKind.None,
            },
            "plate_check" => CommandKind.PlateCheck,
            "plate_calibrate" => CommandKind.PlateCalibrate,
            "plate_calibrate_stop" => CommandKind.PlateCalibrateStop,
            _ => CommandKind.None,
        };
        return (parts[0], kind);
    }

    /// <summary>The PNG in a fileDetails reply: null when there was no reply (try again later), empty
    /// when the file has no thumbnail.</summary>
    public static byte[]? PreviewImage(JsonElement? fileDetailsReply)
    {
        if (fileDetailsReply is not { } reply) return null;
        if (!reply.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("file_details", out var details) || details.ValueKind != JsonValueKind.Object
            || PrinterControlEndpoints.FileThumbnail(details) is not { } base64)
            return [];
        try { return Convert.FromBase64String(base64); }
        catch (FormatException) { return []; }
    }

    /// <summary>The queue job behind the file the printer reports. The printer prefixes uploaded files
    /// with a timestamp ("20261207-185751-Part.gcode" for queue file "Part.gcode"). The active job wins,
    /// then the most recently started one.</summary>
    public static QueueJob? QueueJobFor(IEnumerable<QueueJob> jobs, string printerFile) =>
        jobs.Where(j => printerFile == j.FileName || printerFile.EndsWith("-" + j.FileName, StringComparison.Ordinal))
            .OrderByDescending(j => j.IsActive)
            .ThenByDescending(j => j.StartedAt ?? DateTimeOffset.MinValue)
            .FirstOrDefault();

    /// <summary>Temperature and time for drying this unit: its suggested preset, or the defaults.</summary>
    public static (int TargetTemp, int Minutes) DryingSettings(AceBox box) => DryingPresets.Settings(box);

    private static string Slug(string name)
    {
        var chars = name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_').ToArray();
        var slug = string.Join('_', new string(chars).Split('_', StringSplitOptions.RemoveEmptyEntries));
        return slug.Length == 0 ? "kobra" : slug;
    }
}

public record HaConnectionStatus(bool Enabled, bool Connected, string? LastError, DateTimeOffset? LastErrorAt, DateTimeOffset? ConnectedSince);

/// <summary>
/// Publishes the active printer and queue to Home Assistant over the user's broker and runs the
/// commands HA sends back. Never blocks the rest of the app: a missing or wrong broker just means
/// retrying with backoff (5 s up to 5 min), with the error shown on the settings page.
/// </summary>
public class HomeAssistantMqttService(
    AppSettings appSettings,
    IConfiguration config,
    PrinterState printerState,
    PrintQueueService queue,
    MqttMonitorService printerMqtt,
    PrintStatisticsService statistics,
    PlateCheckService plate,
    ILogger<HomeAssistantMqttService> logger) : BackgroundService
{
    // The step size of the move buttons, as chosen in HA (the dashboard keeps its own).
    private volatile int _moveStep = 1;
    private CancellationTokenSource? _restart;
    private volatile HaConnectionStatus _status = new(false, false, null, null, null);

    public HaConnectionStatus Status => _status;

    public (HomeAssistantSettings Settings, IReadOnlySet<string> FromEnvironment) Effective() =>
        HomeAssistantSettings.Resolve(appSettings.HomeAssistant, config);

    /// <summary>Reconnect with the current settings (after they were saved, or the printer list changed).</summary>
    public void Restart() => _restart?.Cancel();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var backoff = TimeSpan.FromSeconds(5);
        while (!stoppingToken.IsCancellationRequested)
        {
            _restart = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var ct = _restart.Token;
            var (settings, _) = Effective();
            if (!settings.Enabled || string.IsNullOrWhiteSpace(settings.Host))
            {
                _status = new(settings.Enabled, false, settings.Enabled ? "No broker host set" : null, null, null);
                await WaitAsync(Timeout.InfiniteTimeSpan, ct);
                continue;
            }

            try
            {
                await RunAsync(settings, ct);
                backoff = TimeSpan.FromSeconds(5);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                backoff = TimeSpan.FromSeconds(5); // settings changed: reconnect right away
                _status = _status with { Connected = false };
            }
            catch (Exception ex)
            {
                _status = new(true, false, ex.Message, DateTimeOffset.UtcNow, null);
                logger.LogWarning("Home Assistant MQTT: {Error}; retrying in {Delay}s", ex.Message, (int)backoff.TotalSeconds);
                await WaitAsync(backoff, ct);
                backoff = TimeSpan.FromSeconds(Math.Min(300, backoff.TotalSeconds * 2));
            }
        }
    }

    private static async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); } catch (OperationCanceledException) { }
    }

    private async Task RunAsync(HomeAssistantSettings s, CancellationToken ct)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(s.Host, s.Port)
            .WithClientId("kobracharmer-" + Environment.MachineName.ToLowerInvariant())
            .WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(30))
            .WithWillTopic(HaDiscovery.AppStatusTopic(s))
            .WithWillPayload(HaDiscovery.Offline)
            .WithWillRetain()
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce);
        if (!string.IsNullOrEmpty(s.Username)) builder.WithCredentials(s.Username, s.Password);
        if (s.UseTls) builder.WithTlsOptions(o => o.UseTls());

        var disconnected = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += e =>
        {
            disconnected.TrySetResult(e.Exception?.Message ?? e.Reason.ToString());
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += e => HandleCommandAsync(s, e.ApplicationMessage.Topic, e.ApplicationMessage.ConvertPayloadToString(), ct);

        var result = await client.ConnectAsync(builder.Build(), ct);
        if (result.ResultCode != MqttClientConnectResultCode.Success)
            throw new InvalidOperationException($"Broker refused the connection: {result.ResultCode}");
        logger.LogInformation("Home Assistant MQTT: connected to {Host}:{Port}", s.Host, s.Port);
        _status = new(true, true, null, null, DateTimeOffset.UtcNow);

        await client.SubscribeAsync(HaDiscovery.CommandSubscription(s), MqttQualityOfServiceLevel.AtLeastOnce, ct);
        await PublishAsync(client, HaDiscovery.AppStatusTopic(s), HaDiscovery.Online, true, ct);

        string? lastConfigKey = null, lastState = null, lastAvailability = null, lastPrinterId = null, lastPreviewFile = null, lastControls = null;
        var nextPreviewTry = DateTimeOffset.MinValue;
        var published = new HashSet<string>();
        // ACE units after the first, per printer. One that is gone keeps its entities (they read "unknown"):
        // a loose cable must not throw away their history in Home Assistant.
        var moreAces = new Dictionary<string, SortedSet<int>>();
        var lastStatistics = new Dictionary<string, string>();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (disconnected.Task.IsCompleted) throw new InvalidOperationException("Disconnected: " + disconnected.Task.Result);

                // Discovery: every printer profile is a device; re-sent when profiles, names or firmware change.
                var firmware = printerState.PrinterVersion;
                if (appSettings.ActivePrinterId is { } activeId && printerState.ConnectionStatus == "connected")
                    foreach (var box in printerState.AceBoxes.Skip(1))
                    {
                        if (!moreAces.TryGetValue(activeId, out var numbers)) moreAces[activeId] = numbers = [];
                        numbers.Add(box.Id + 1);
                    }
                var currency = appSettings.FilamentPrices.Currency;
                var configKey = string.Join('|', appSettings.Printers.Select(p => p.Id + ":" + p.Name)) + "|" + firmware + "|" + currency
                    + "|" + string.Join(';', moreAces.Select(entry => entry.Key + ":" + string.Join(',', entry.Value)));
                if (configKey != lastConfigKey)
                {
                    foreach (var removed in published.Except(appSettings.Printers.Select(p => p.Id)).ToList())
                    {
                        foreach (var topic in HaDiscovery.ConfigTopics(s, removed)) await PublishAsync(client, topic, "", true, ct);
                        await PublishAsync(client, HaDiscovery.StatisticsTopic(s, removed), "", true, ct);
                        await PublishAsync(client, HaDiscovery.ControlsTopic(s, removed), "", true, ct);
                        lastStatistics.Remove(removed);
                        published.Remove(removed);
                    }
                    foreach (var p in appSettings.Printers)
                    {
                        var fw = p.Id == appSettings.ActivePrinterId ? firmware : null;
                        foreach (var (topic, payload) in HaDiscovery.Configs(s, p, fw, currency, moreAces.GetValueOrDefault(p.Id))) await PublishAsync(client, topic, payload, true, ct);
                        published.Add(p.Id);
                        if (p.Id != appSettings.ActivePrinterId) await PublishAsync(client, HaDiscovery.AvailabilityTopic(s, p.Id), HaDiscovery.Offline, true, ct);
                    }
                    lastConfigKey = configKey;
                    lastState = null; // HA needs a state after (re)discovery
                    lastControls = null;
                    lastAvailability = null;
                    lastStatistics.Clear();
                }

                // Statistics of every printer, also the inactive ones: they don't need a connection.
                foreach (var p in appSettings.Printers)
                {
                    var stats = JsonSerializer.Serialize(statistics.View(p.Id), JsonOptions);
                    if (lastStatistics.GetValueOrDefault(p.Id) == stats) continue;
                    await PublishAsync(client, HaDiscovery.StatisticsTopic(s, p.Id), stats, true, ct);
                    lastStatistics[p.Id] = stats;
                }

                var active = appSettings.ActivePrinter;
                if (active != null)
                {
                    if (active.Id != lastPrinterId)
                    {
                        if (lastPrinterId != null) await PublishAsync(client, HaDiscovery.AvailabilityTopic(s, lastPrinterId), HaDiscovery.Offline, true, ct);
                        lastPrinterId = active.Id;
                        lastState = null;
                        lastControls = null;
                        lastAvailability = null;
                        lastPreviewFile = null;
                    }

                    // Only publish when something changed, not every cycle.
                    var state = JsonSerializer.Serialize(ApiV1.BuildStatus(printerState.Snapshot(), queue.View()), JsonOptions);
                    if (state != lastState)
                    {
                        await PublishAsync(client, HaDiscovery.StateTopic(s, active.Id), state, true, ct);
                        lastState = state;
                    }
                    var controls = JsonSerializer.Serialize(Controls(active), JsonOptions);
                    if (controls != lastControls)
                    {
                        await PublishAsync(client, HaDiscovery.ControlsTopic(s, active.Id), controls, true, ct);
                        lastControls = controls;
                    }
                    // Preview: fetched from the printer once per file. A failed fetch (printer busy
                    // or offline) is retried after 30 s; a file without a thumbnail keeps the last image.
                    var file = printerState.Filename;
                    if (!string.IsNullOrEmpty(file) && file != lastPreviewFile && DateTimeOffset.UtcNow >= nextPreviewTry
                        && printerState.ConnectionStatus == "connected")
                    {
                        var reply = await printerMqtt.SendFileCommandAsync("fileDetails", new { root = "local", filename = file }, ct, useWebTopic: true);
                        var png = HaDiscovery.PreviewImage(reply);
                        // Files the printer has no thumbnail for (e.g. a queue upload): the queue's own.
                        if (png is { Length: 0 }) png = QueuePreview(file);
                        if (png == null) nextPreviewTry = DateTimeOffset.UtcNow.AddSeconds(30);
                        else
                        {
                            lastPreviewFile = file;
                            if (png.Length > 0)
                                await client.PublishAsync(new MqttApplicationMessageBuilder()
                                    .WithTopic(HaDiscovery.PreviewTopic(s, active.Id))
                                    .WithPayload(png)
                                    .WithRetainFlag()
                                    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                                    .Build(), ct);
                        }
                    }

                    var availability = printerState.ConnectionStatus == "connected" ? HaDiscovery.Online : HaDiscovery.Offline;
                    if (availability != lastAvailability)
                    {
                        await PublishAsync(client, HaDiscovery.AvailabilityTopic(s, active.Id), availability, true, ct);
                        lastAvailability = availability;
                    }
                }

                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(2), ct), disconnected.Task);
            }
        }
        finally
        {
            if (client.IsConnected)
            {
                // A clean shutdown: say so ourselves (the LWT only fires on an unexpected drop).
                try
                {
                    await PublishAsync(client, HaDiscovery.AppStatusTopic(s), HaDiscovery.Offline, true, CancellationToken.None);
                    await client.DisconnectAsync();
                }
                catch (Exception) { }
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The PNG thumbnail of the queue job that printed this file, or empty.</summary>
    private byte[] QueuePreview(string printerFile)
    {
        try
        {
            if (HaDiscovery.QueueJobFor(queue.View().Jobs, printerFile) is { } job
                && queue.Thumbnail(job.Id, out _) is { ContentType: "image/png" } thumbnail)
                return File.ReadAllBytes(thumbnail.Path);
        }
        catch (IOException ex)
        {
            logger.LogWarning("Home Assistant: queue thumbnail for {File} not readable: {Error}", printerFile, ex.Message);
        }
        return [];
    }

    private static Task PublishAsync(IMqttClient client, string topic, string payload, bool retain, CancellationToken ct) =>
        client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithRetainFlag(retain)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build(), ct);

    private async Task HandleCommandAsync(HomeAssistantSettings s, string topic, string payload, CancellationToken ct)
    {
        var (printerId, kind) = HaDiscovery.ParseCommand(s, topic, payload);
        if (kind == HaDiscovery.CommandKind.None) return;
        // Bookkeeping, not a printer command: fine for a printer that isn't connected.
        if (kind == HaDiscovery.CommandKind.NozzleReplaced)
        {
            if (appSettings.Printers.Any(p => p.Id == printerId)) statistics.NozzleReplaced(printerId);
            return;
        }
        // Commands only go to the printer that is actually connected right now.
        if (printerId != appSettings.ActivePrinterId)
        {
            logger.LogInformation("Home Assistant: ignored {Command} for inactive printer {Printer}", kind, printerId);
            return;
        }
        logger.LogInformation("Home Assistant: {Command}", kind);
        try
        {
            var ok = kind switch
            {
                HaDiscovery.CommandKind.Pause => await printerMqtt.SendPrintCommandAsync("pause", ct),
                HaDiscovery.CommandKind.Resume => await printerMqtt.SendPrintCommandAsync("resume", ct),
                HaDiscovery.CommandKind.Stop => await printerMqtt.SendPrintCommandAsync("stop", ct),
                // Same rules as the web UI: refused while the printer is busy or offline.
                HaDiscovery.CommandKind.PlateCleared => queue.ConfirmPlateClear(),
                HaDiscovery.CommandKind.LightOn => await printerMqtt.SetLightAsync(printerState.LightType ?? 1, true, 100, ct) == PrintSettingsOutcome.Confirmed,
                HaDiscovery.CommandKind.LightOff => await printerMqtt.SetLightAsync(printerState.LightType ?? 1, false, 100, ct) == PrintSettingsOutcome.Confirmed,
                HaDiscovery.CommandKind.SpeedSilent => await SetSpeedModeAsync(1, ct),
                HaDiscovery.CommandKind.SpeedStandard => await SetSpeedModeAsync(2, ct),
                HaDiscovery.CommandKind.SpeedSport => await SetSpeedModeAsync(3, ct),
                HaDiscovery.CommandKind.DryStart => await SetDryingAsync(true, HaDiscovery.AceNumber(topic), ct),
                HaDiscovery.CommandKind.DryStop => await SetDryingAsync(false, HaDiscovery.AceNumber(topic), ct),
                HaDiscovery.CommandKind.MoveStep1 => SetMoveStep(1),
                HaDiscovery.CommandKind.MoveStep5 => SetMoveStep(5),
                HaDiscovery.CommandKind.MoveStep10 => SetMoveStep(10),
                HaDiscovery.CommandKind.HomeAll => await MoveAsync(printerId, "all", null),
                HaDiscovery.CommandKind.PlateCheck when appSettings.ActivePrinter is { } printer =>
                    (await plate.CheckAsync(printer, ct)).Status != PlateCheckResult.Unknown,
                HaDiscovery.CommandKind.PlateCalibrate => StartCalibration(printerId),
                HaDiscovery.CommandKind.PlateCalibrateStop => plate.CancelCalibration(printerId),
                _ when HaDiscovery.Move(kind) is var (axis, direction) => await MoveAsync(printerId, axis, direction * _moveStep),
                _ => false,
            };
            if (!ok) logger.LogWarning("Home Assistant: {Command} was not carried out (not possible now, not connected, or not confirmed by the printer)", kind);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Home Assistant: {Command} failed", kind);
        }
    }

    // What the controls topic carries: the latest plate check, the calibration and the move step.
    private object Controls(PrinterProfile printer)
    {
        var result = plate.LastResult(printer.Id);
        var info = plate.CalibrationInfo(printer.Id);
        var calibration = plate.CalibrationStatus(printer.Id);
        return new
        {
            check = result?.Status,
            changedPercent = result?.ChangedPercent,
            checkedAt = result?.CheckedAt,
            message = result?.Message,
            calibration = calibration is { Running: true } ? "running"
                : calibration?.Error != null ? "failed"
                : info != null ? "calibrated" : "not_calibrated",
            calibrationPhase = calibration?.Phase,
            calibrationZ = calibration?.Z,
            calibrationPictures = calibration?.Pictures,
            calibrationError = calibration?.Error,
            calibratedAt = info?.CalibratedAt,
            minZ = info?.MinZ,
            maxZ = info?.MaxZ,
            moveStep = _moveStep,
        };
    }

    private async Task<bool> MoveAsync(string printerId, string axis, int? distanceMm)
    {
        var outcome = await PrinterMoves.RunAsync(printerMqtt, printerState, appSettings, printerId, axis, distanceMm);
        if (!outcome.Ok) logger.LogWarning("Home Assistant: move not carried out: {Error}", outcome.Error);
        return outcome.Ok;
    }

    private bool StartCalibration(string printerId)
    {
        if (appSettings.Printers.FirstOrDefault(p => p.Id == printerId) is not { } printer) return false;
        if (plate.StartCalibration(printer) is not { } error) return true;
        logger.LogWarning("Home Assistant: calibration not started: {Error}", error);
        return false;
    }

    private bool SetMoveStep(int step)
    {
        _moveStep = step;
        return true;
    }

    private async Task<bool> SetSpeedModeAsync(int mode, CancellationToken ct) =>
        await printerMqtt.SendPrintSettingsAsync(new PrintSettings(SpeedMode: mode), ct) == PrintSettingsOutcome.Confirmed;

    /// <summary>Drying on one ACE (the first without a number), with the preset for the loaded materials (as the web UI suggests).</summary>
    private async Task<bool> SetDryingAsync(bool on, int? aceNumber, CancellationToken ct)
    {
        var boxes = printerState.AceBoxes;
        if ((aceNumber == null ? boxes.FirstOrDefault() : boxes.FirstOrDefault(b => b.Id == aceNumber - 1)) is not { } box) return false;
        var (temp, minutes) = HaDiscovery.DryingSettings(box);
        return await printerMqtt.SetDryingAsync(box.Id, on, temp, minutes, ct) == PrintSettingsOutcome.Confirmed;
    }
}
