using System.Text.Json;
using Kobracharmer;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Kobracharmer.Tests;

public class HaDiscoveryTests
{
    private static readonly HomeAssistantSettings S = new();
    private static readonly PrinterProfile Printer = new("abc123", "Kobra 3 Max", "192.0.2.10");

    private static Dictionary<string, JsonElement> Configs() =>
        HaDiscovery.Configs(S, Printer, "2.4.0").ToDictionary(c => c.Topic, c => JsonDocument.Parse(c.Payload).RootElement);

    [Fact]
    public void One_device_with_all_listed_entities()
    {
        var configs = Configs();
        foreach (var topic in new[]
        {
            "homeassistant/sensor/kobra_abc123/state/config", "homeassistant/sensor/kobra_abc123/progress/config",
            "homeassistant/sensor/kobra_abc123/layer/config", "homeassistant/sensor/kobra_abc123/remaining/config",
            "homeassistant/sensor/kobra_abc123/elapsed/config", "homeassistant/sensor/kobra_abc123/file/config",
            "homeassistant/sensor/kobra_abc123/nozzle_temp/config", "homeassistant/sensor/kobra_abc123/bed_target/config",
            "homeassistant/sensor/kobra_abc123/fan/config", "homeassistant/sensor/kobra_abc123/queue_waiting/config",
            "homeassistant/sensor/kobra_abc123/queue_next/config", "homeassistant/binary_sensor/kobra_abc123/connected/config",
            "homeassistant/binary_sensor/kobra_abc123/printing/config", "homeassistant/binary_sensor/kobra_abc123/queue_paused/config",
            "homeassistant/binary_sensor/kobra_abc123/plate_clear/config", "homeassistant/button/kobra_abc123/pause/config",
            "homeassistant/button/kobra_abc123/resume/config", "homeassistant/button/kobra_abc123/stop/config",
            "homeassistant/button/kobra_abc123/plate_cleared/config", "homeassistant/switch/kobra_abc123/light/config",
        })
            Assert.True(configs.ContainsKey(topic), topic);

        var ids = configs.Values.Select(c => c.GetProperty("device").GetProperty("identifiers")[0].GetString()).Distinct();
        Assert.Equal(["kobra_abc123"], ids);
        var device = configs.Values.First().GetProperty("device");
        Assert.Equal("Kobra 3 Max", device.GetProperty("name").GetString());
        Assert.Equal("2.4.0", device.GetProperty("sw_version").GetString());
        Assert.Equal(configs.Count, configs.Values.Select(c => c.GetProperty("unique_id").GetString()).Distinct().Count());
    }

    [Fact]
    public void Movement_and_the_plate_camera_are_in_home_assistant()
    {
        var c = Configs();
        foreach (var key in new[] { "move_x_minus", "move_x_plus", "move_y_minus", "move_y_plus", "move_z_minus", "move_z_plus", "home_all", "plate_check" })
        {
            var button = c[$"homeassistant/button/kobra_abc123/{key}/config"];
            Assert.Equal($"kobracharmer/abc123/cmd/{key}", button.GetProperty("command_topic").GetString());
            Assert.Equal(2, button.GetProperty("availability").GetArrayLength());   // needs the printer
        }

        var step = c["homeassistant/select/kobra_abc123/move_step/config"];
        Assert.Equal("kobracharmer/abc123/controls", step.GetProperty("state_topic").GetString());
        Assert.Equal(["1 mm", "5 mm", "10 mm"], step.GetProperty("options").EnumerateArray().Select(o => o.GetString()));
        Assert.Equal("{{ value_json.moveStep }} mm", step.GetProperty("value_template").GetString());

        var camera = c["homeassistant/sensor/kobra_abc123/plate_camera/config"];
        Assert.Equal("kobracharmer/abc123/controls", camera.GetProperty("state_topic").GetString());
        Assert.Equal("kobracharmer/abc123/controls", camera.GetProperty("json_attributes_topic").GetString());
        Assert.Equal("kobracharmer/abc123/controls",
            c["homeassistant/sensor/kobra_abc123/plate_calibration/config"].GetProperty("state_topic").GetString());

        // Calibration moves the plate over its whole height: off until enabled on purpose.
        var calibrate = c["homeassistant/button/kobra_abc123/plate_calibrate/config"];
        Assert.False(calibrate.GetProperty("enabled_by_default").GetBoolean());
        Assert.Equal("config", calibrate.GetProperty("entity_category").GetString());
        Assert.True(c.ContainsKey("homeassistant/button/kobra_abc123/plate_calibrate_stop/config"));
        Assert.Equal(("z", -1), HaDiscovery.Move(HaDiscovery.CommandKind.MoveZMinus));
        Assert.Null(HaDiscovery.Move(HaDiscovery.CommandKind.HomeAll));
    }

    [Fact]
    public void Sensors_read_the_state_topic_and_buttons_write_commands()
    {
        var c = Configs();
        var progress = c["homeassistant/sensor/kobra_abc123/progress/config"];
        Assert.Equal("kobracharmer/abc123/state", progress.GetProperty("state_topic").GetString());
        Assert.Equal("{{ value_json.progress }}", progress.GetProperty("value_template").GetString());
        Assert.Equal("%", progress.GetProperty("unit_of_measurement").GetString());

        var stop = c["homeassistant/button/kobra_abc123/stop/config"];
        Assert.Equal("kobracharmer/abc123/cmd/stop", stop.GetProperty("command_topic").GetString());
        Assert.False(stop.TryGetProperty("state_topic", out _));

        var light = c["homeassistant/switch/kobra_abc123/light/config"];
        Assert.Equal("kobracharmer/abc123/cmd/light", light.GetProperty("command_topic").GetString());
        Assert.Equal("kobracharmer/abc123/state", light.GetProperty("state_topic").GetString());
    }

    [Fact]
    public void Printer_entities_depend_on_printer_availability_queue_entities_only_on_the_app()
    {
        static string[] Topics(JsonElement c) => c.GetProperty("availability").EnumerateArray().Select(a => a.GetProperty("topic").GetString()!).ToArray();
        var c = Configs();
        Assert.Equal(["kobracharmer/status", "kobracharmer/abc123/availability"], Topics(c["homeassistant/sensor/kobra_abc123/nozzle_temp/config"]));
        Assert.Equal(["kobracharmer/status"], Topics(c["homeassistant/sensor/kobra_abc123/queue_waiting/config"]));
        Assert.Equal(["kobracharmer/status"], Topics(c["homeassistant/binary_sensor/kobra_abc123/connected/config"]));
        Assert.All(c.Values, v => Assert.Equal("all", v.GetProperty("availability_mode").GetString()));
    }

    [Fact]
    public void Templates_render_against_the_api_status_shape()
    {
        // The state payload is ApiV1.StatusResponse with web (camelCase) naming; every
        // value_json.<name> the configs use must exist in it.
        var status = ApiV1.BuildStatus(AceState().Snapshot(),
            new QueueView("abc123", "Kobra", false, null, false, false, false, false, []));
        var json = JsonSerializer.Serialize(status, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var root = JsonDocument.Parse(json).RootElement;
        foreach (var c in Configs().Values.Where(c => c.TryGetProperty("value_template", out _)
                     && c.GetProperty("state_topic").GetString() == "kobracharmer/abc123/state"))
        {
            var template = c.GetProperty("value_template").GetString()!;
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(template, @"value_json\.([A-Za-z]+)(?:\.([A-Za-z]+))?"))
            {
                Assert.True(root.TryGetProperty(m.Groups[1].Value, out var v), template);
                if (m.Groups[2].Success) Assert.True(v.TryGetProperty(m.Groups[2].Value, out _), template);
            }
        }
    }

    [Fact]
    public void Statistics_sensors_read_their_own_topic_and_render_against_the_view()
    {
        var c = HaDiscovery.Configs(S, Printer, "2.4.0", "USD").ToDictionary(x => x.Topic, x => JsonDocument.Parse(x.Payload).RootElement);
        var view = new StatisticsView("abc123", 3, 1, 0, 7200, 250, 5.5, "USD", 250, 40, null, false);
        var root = JsonDocument.Parse(JsonSerializer.Serialize(view, new JsonSerializerOptions(JsonSerializerDefaults.Web))).RootElement;
        foreach (var key in new[] { "print_count", "print_count_failed", "print_time_total", "filament_used_total",
                     "filament_cost_total", "nozzle_filament_total", "nozzle_abrasive_filament" })
        {
            var config = c[$"homeassistant/sensor/kobra_abc123/{key}/config"];
            Assert.Equal("kobracharmer/abc123/statistics", config.GetProperty("state_topic").GetString());
            // Only the app's availability: the totals stay readable while the printer is off.
            Assert.Single(config.GetProperty("availability").EnumerateArray());
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(
                         config.GetProperty("value_template").GetString()!, @"value_json\.([A-Za-z]+)"))
                Assert.True(root.TryGetProperty(m.Groups[1].Value, out _), key);
        }
        var cost = c["homeassistant/sensor/kobra_abc123/filament_cost_total/config"];
        Assert.Equal("USD", cost.GetProperty("unit_of_measurement").GetString());
        Assert.Equal("monetary", cost.GetProperty("device_class").GetString());
        Assert.Equal("total_increasing", c["homeassistant/sensor/kobra_abc123/print_count/config"].GetProperty("state_class").GetString());

        Assert.Equal("kobracharmer/abc123/cmd/nozzle_replaced",
            c["homeassistant/button/kobra_abc123/nozzle_replaced/config"].GetProperty("command_topic").GetString());
        Assert.Equal(("abc123", HaDiscovery.CommandKind.NozzleReplaced),
            HaDiscovery.ParseCommand(S, "kobracharmer/abc123/cmd/nozzle_replaced", "PRESS"));

        var remaining = c["homeassistant/sensor/kobra_abc123/ace_slot_3_remaining/config"];
        Assert.Equal("%", remaining.GetProperty("unit_of_measurement").GetString());
        Assert.Contains("remainingPercent", remaining.GetProperty("value_template").GetString());
        Assert.Equal(2, remaining.GetProperty("availability").GetArrayLength());
    }

    /// <summary>A printer with the ACE Pro from a real Kobra S1 Max capture.</summary>
    private static PrinterState AceState()
    {
        var state = new PrinterState();
        using var report = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ace-pro-s1max-no-rfid.json")));
        state.ApplyMessage("multiColorBox", report.RootElement);
        return state;
    }

    [Fact]
    public void Ace_speed_and_drying_entities()
    {
        var c = Configs();
        foreach (var key in new[] { "ace_temp", "ace_humidity", "ace_loaded_slot", "ace_slot_1", "ace_slot_4", "ace_dry_target", "ace_dry_remaining", "ace_dry_preset" })
            Assert.True(c.ContainsKey($"homeassistant/sensor/kobra_abc123/{key}/config"), key);
        Assert.True(c.ContainsKey("homeassistant/binary_sensor/kobra_abc123/ace_drying/config"));
        Assert.True(c.ContainsKey("homeassistant/binary_sensor/kobra_abc123/ace_auto_feed/config"));
        Assert.Equal("kobracharmer/abc123/cmd/ace_dry_start",
            c["homeassistant/button/kobra_abc123/ace_dry_start/config"].GetProperty("command_topic").GetString());

        var speed = c["homeassistant/select/kobra_abc123/speed_mode/config"];
        Assert.Equal("kobracharmer/abc123/cmd/speed_mode", speed.GetProperty("command_topic").GetString());
        Assert.Equal("kobracharmer/abc123/state", speed.GetProperty("state_topic").GetString());
        Assert.Equal(["Silent", "Standard", "Sport"], speed.GetProperty("options").EnumerateArray().Select(o => o.GetString()));

        var slot = c["homeassistant/sensor/kobra_abc123/ace_slot_2/config"];
        Assert.Contains("selectattr('slot', 'eq', 2)", slot.GetProperty("value_template").GetString());
        Assert.Contains("remaining_grams", slot.GetProperty("json_attributes_template").GetString());
        Assert.Contains("remaining_percent", slot.GetProperty("json_attributes_template").GetString());
        Assert.Equal("kobracharmer/abc123/state", slot.GetProperty("json_attributes_topic").GetString());
    }

    [Fact]
    public void Print_preview_is_an_image_on_its_own_topic()
    {
        var preview = Configs()["homeassistant/image/kobra_abc123/preview/config"];
        Assert.Equal("kobracharmer/abc123/preview", preview.GetProperty("image_topic").GetString());
        Assert.Equal("image/png", preview.GetProperty("content_type").GetString());
        Assert.False(preview.TryGetProperty("state_topic", out _));
        Assert.False(preview.TryGetProperty("command_topic", out _));
    }

    [Fact]
    public void Preview_image_from_a_file_details_reply()
    {
        Assert.Null(HaDiscovery.PreviewImage(null));
        static JsonElement Reply(string details) => JsonDocument.Parse($$$"""{"data":{"file_details":{{{details}}}}}""").RootElement;
        Assert.Equal([1, 2, 3], HaDiscovery.PreviewImage(Reply("""{"png_image":"AQID"}""")));
        // A file without a thumbnail answers with empty strings (#89).
        Assert.Empty(HaDiscovery.PreviewImage(Reply("""{"png_image":"","thumbnail":""}"""))!);
        Assert.Empty(HaDiscovery.PreviewImage(JsonDocument.Parse("""{"data":{}}""").RootElement)!);
    }

    [Fact]
    public void Queue_job_matches_the_printers_timestamped_file_name()
    {
        static QueueJob Job(string id, string file, QueueJobStatus status, int startedMinutesAgo) => new()
        {
            Id = id, PrinterId = "abc123", FileName = file, Status = status,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-startedMinutesAgo),
        };
        var jobs = new[]
        {
            Job("old", "Part.gcode", QueueJobStatus.Completed, 300),
            Job("new", "Part.gcode", QueueJobStatus.Completed, 30),
            Job("other", "Other.gcode", QueueJobStatus.Printing, 5),
        };
        Assert.Equal("new", HaDiscovery.QueueJobFor(jobs, "20261207-185751-Part.gcode")?.Id);
        Assert.Equal("new", HaDiscovery.QueueJobFor(jobs, "Part.gcode")?.Id);
        Assert.Equal("other", HaDiscovery.QueueJobFor(jobs, "Other.gcode")?.Id);
        Assert.Null(HaDiscovery.QueueJobFor(jobs, "MyPart.gcode"));
    }

    [Fact]
    public void Status_numbers_ace_slots_from_one()
    {
        var status = ApiV1.BuildStatus(AceState().Snapshot(),
            new QueueView("abc123", "Kobra", false, null, false, false, false, false, []));
        Assert.NotNull(status.Ace);
        Assert.Equal(27, status.Ace.Temp);
        Assert.Equal(21, status.Ace.Humidity);
        Assert.Equal(4, status.Ace.LoadedSlot); // loaded_slot 3 on the wire
        Assert.True(status.Ace.AutoFeed);
        Assert.False(status.Ace.Drying);
        Assert.Equal([1, 2, 3, 4], status.Ace.Slots.Select(s => s.Slot));
        Assert.Equal("ASA", status.Ace.Slots[1].Type);
        Assert.Equal("#212721", status.Ace.Slots[1].Color);
        Assert.Null(status.Ace.Slots[1].RemainingPercent); // no RFID tag: unknown, not empty
    }

    [Fact]
    public void Status_without_ace_has_no_ace_block()
    {
        var status = ApiV1.BuildStatus(new PrinterState().Snapshot(),
            new QueueView("abc123", "Kobra", false, null, false, false, false, false, []));
        Assert.Null(status.Ace);
    }

    [Fact]
    public void Drying_uses_the_preset_for_the_loaded_materials()
    {
        // PETG, ASA, PETG and PLA+ loaded: PLA is the most heat-sensitive.
        Assert.Equal((45, 360), HaDiscovery.DryingSettings(AceState().AceBoxes[0]));
        Assert.Equal((HaDiscovery.DefaultDryingTemp, HaDiscovery.DefaultDryingMinutes),
            HaDiscovery.DryingSettings(new AceBox(0, null, null, [], null, null, null, null)));
    }

    [Fact]
    public void Drying_remaining_time_and_run_out_refill_are_read()
    {
        using var report = JsonDocument.Parse("""
            {"action":"getInfo","data":{"multi_color_box":[{"id":0,"auto_feed":0,"drying_status":{"status":1,"target_temp":45,"duration":360,"remain_time":125}}]}}
            """);
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);
        var box = state.AceBoxes[0];
        Assert.Equal(125, box.DryingRemainingMinutes);
        Assert.False(box.AutoFeed);
    }

    [Fact]
    public void Custom_prefixes_are_used()
    {
        var s = new HomeAssistantSettings { DiscoveryPrefix = "ha", BaseTopic = "kobra" };
        var (topic, payload) = HaDiscovery.Configs(s, Printer, null).First();
        Assert.StartsWith("ha/", topic);
        Assert.Contains("\"kobra/status\"", payload);
        Assert.DoesNotContain("sw_version", payload);
    }

    [Theory]
    [InlineData("kobracharmer/abc123/cmd/pause", "PRESS", HaDiscovery.CommandKind.Pause)]
    [InlineData("kobracharmer/abc123/cmd/resume", "PRESS", HaDiscovery.CommandKind.Resume)]
    [InlineData("kobracharmer/abc123/cmd/stop", "PRESS", HaDiscovery.CommandKind.Stop)]
    [InlineData("kobracharmer/abc123/cmd/plate_cleared", "PRESS", HaDiscovery.CommandKind.PlateCleared)]
    [InlineData("kobracharmer/abc123/cmd/light", "ON", HaDiscovery.CommandKind.LightOn)]
    [InlineData("kobracharmer/abc123/cmd/light", "off", HaDiscovery.CommandKind.LightOff)]
    [InlineData("kobracharmer/abc123/cmd/light", "toggle", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/cmd/speed_mode", "Silent", HaDiscovery.CommandKind.SpeedSilent)]
    [InlineData("kobracharmer/abc123/cmd/speed_mode", "Standard", HaDiscovery.CommandKind.SpeedStandard)]
    [InlineData("kobracharmer/abc123/cmd/speed_mode", "Sport", HaDiscovery.CommandKind.SpeedSport)]
    [InlineData("kobracharmer/abc123/cmd/speed_mode", "Ludicrous", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/cmd/ace_dry_start", "PRESS", HaDiscovery.CommandKind.DryStart)]
    [InlineData("kobracharmer/abc123/cmd/ace_2_dry_start", "PRESS", HaDiscovery.CommandKind.DryStart)]
    [InlineData("kobracharmer/abc123/cmd/ace_2_dry_stop", "PRESS", HaDiscovery.CommandKind.DryStop)]
    [InlineData("kobracharmer/abc123/cmd/ace_2_dry_nothing", "PRESS", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/cmd/ace_dry_stop", "PRESS", HaDiscovery.CommandKind.DryStop)]
    [InlineData("kobracharmer/abc123/cmd/move_x_minus", "PRESS", HaDiscovery.CommandKind.MoveXMinus)]
    [InlineData("kobracharmer/abc123/cmd/move_y_plus", "PRESS", HaDiscovery.CommandKind.MoveYPlus)]
    [InlineData("kobracharmer/abc123/cmd/move_z_plus", "PRESS", HaDiscovery.CommandKind.MoveZPlus)]
    [InlineData("kobracharmer/abc123/cmd/home_all", "PRESS", HaDiscovery.CommandKind.HomeAll)]
    [InlineData("kobracharmer/abc123/cmd/move_step", "5 mm", HaDiscovery.CommandKind.MoveStep5)]
    [InlineData("kobracharmer/abc123/cmd/move_step", "2 mm", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/cmd/plate_check", "PRESS", HaDiscovery.CommandKind.PlateCheck)]
    [InlineData("kobracharmer/abc123/cmd/plate_calibrate", "PRESS", HaDiscovery.CommandKind.PlateCalibrate)]
    [InlineData("kobracharmer/abc123/cmd/plate_calibrate_stop", "PRESS", HaDiscovery.CommandKind.PlateCalibrateStop)]
    [InlineData("kobracharmer/abc123/cmd/format_disk", "PRESS", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/state", "{}", HaDiscovery.CommandKind.None)]
    [InlineData("other/abc123/cmd/stop", "PRESS", HaDiscovery.CommandKind.None)]
    [InlineData("kobracharmer/abc123/cmd/stop/extra", "PRESS", HaDiscovery.CommandKind.None)]
    public void Parses_commands(string topic, string payload, HaDiscovery.CommandKind kind)
    {
        var (printerId, parsed) = HaDiscovery.ParseCommand(S, topic, payload);
        Assert.Equal(kind, parsed);
        if (kind != HaDiscovery.CommandKind.None) Assert.Equal("abc123", printerId);
    }

    [Fact]
    public void Removing_a_printer_clears_every_config_topic() =>
        Assert.Empty(HaDiscovery.Configs(S, Printer, null, moreAces: [2, 3, 4]).Select(c => c.Topic).Except(HaDiscovery.ConfigTopics(S, "abc123")));

    /// <summary>The same capture with a second, drying ACE.</summary>
    private static PrinterState TwoAces()
    {
        var state = new PrinterState();
        var report = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ace-pro-s1max-no-rfid.json")))!;
        var boxes = report["data"]!["multi_color_box"]!.AsArray();
        var second = boxes[0]!.DeepClone();
        second["id"] = 1;
        second["temp"] = 44;
        boxes.Add(second);
        using var document = JsonDocument.Parse(report.ToJsonString());
        state.ApplyMessage("multiColorBox", document.RootElement);
        return state;
    }

    [Fact]
    public void Every_further_ace_gets_its_own_entities()
    {
        var status = ApiV1.BuildStatus(TwoAces().Snapshot(),
            new QueueView("abc123", "Kobra", false, null, false, false, false, false, []));
        Assert.Equal((1, 27), (status.Ace!.Number, status.Ace.Temp));
        var more = Assert.Single(status.MoreAces!);
        Assert.Equal((2, 44), (more.Number, more.Temp));

        var one = HaDiscovery.Configs(S, Printer, null).Select(c => c.Topic).ToList();
        var two = HaDiscovery.Configs(S, Printer, null, moreAces: [2]).ToList();
        Assert.DoesNotContain(one, topic => topic.Contains("/ace_2_"));
        Assert.Equal(one.Count(topic => topic.Contains("/ace_")), two.Count(c => c.Topic.Contains("/ace_2_")));
        var temperature = JsonDocument.Parse(two.Single(c => c.Topic.EndsWith("/ace_2_temp/config")).Payload).RootElement;
        Assert.Equal("ACE 2 temperature", temperature.GetProperty("name").GetString());
        Assert.Equal(2, temperature.GetProperty("availability").GetArrayLength());
        Assert.Contains("selectattr('number', 'eq', 2)", temperature.GetProperty("value_template").GetString());
    }

    [Fact]
    public void A_drying_command_names_its_ace()
    {
        Assert.Null(HaDiscovery.AceNumber("kobracharmer/abc123/cmd/ace_dry_start"));
        Assert.Equal(2, HaDiscovery.AceNumber("kobracharmer/abc123/cmd/ace_2_dry_start"));
    }

    [Fact]
    public void Environment_overrides_settings_and_integration_is_off_by_default()
    {
        var (off, _) = HomeAssistantSettings.Resolve(new HomeAssistantSettings(), new ConfigurationBuilder().Build());
        Assert.False(off.Enabled);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HomeAssistant:Enabled"] = "true", ["HomeAssistant:Host"] = "mqtt.lan", ["HomeAssistant:Port"] = "8883", ["HomeAssistant:Password"] = "pw",
        }).Build();
        var (s, env) = HomeAssistantSettings.Resolve(new HomeAssistantSettings { Host = "saved", Username = "u" }, config);
        Assert.True(s.Enabled);
        Assert.Equal("mqtt.lan", s.Host);
        Assert.Equal(8883, s.Port);
        Assert.Equal("u", s.Username);
        Assert.Equal("pw", s.Password);
        Assert.Equal(["Enabled", "Host", "Password", "Port"], env.Order());
    }
}
