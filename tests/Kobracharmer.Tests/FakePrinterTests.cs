using System.Text;
using System.Text.Json;
using Kobracharmer;
using Kobracharmer.Tests.Fakes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Kobracharmer.Tests;

/// <summary>
/// End to end against a fake printer (#54): the real credential handshake, TLS MQTT, queue, upload
/// and print start. Runs one at a time because LanCredentialDiscovery.InfoPort is global.
/// </summary>
[Collection(nameof(FakePrinterTests))]
public class FakePrinterTests
{
    private const string TwoColours = """
        ;LAYER_CHANGE
        G90
        M83
        T0
        G1 X0 Y0 Z0.2
        G1 X20 Y0 E1
        T1
        G1 X20 Y20 E1
        ; filament used [mm] = 120.5, 40.2
        ; filament used [g] = 0.36, 0.12
        ; filament_type = PLA;PETG
        ; filament_colour = #FF0000;#FFFFFF

        """;

    private const string OneColour = """
        ;LAYER_CHANGE
        G1 X0 Y0 Z0.2
        G1 X20 Y0 E1
        ; filament used [mm] = 120.5
        ; filament_type = PLA
        ; filament_colour = #FF0000

        """;

    // ACE unit 0: slot 0 red PLA (ready), slot 1 empty; unit 1: slot 2 white PETG (ready).
    private static readonly object[] Ace =
    [
        new { id = 0, slots = new object[] { new { index = 0, type = "PLA", color = new[] { 255, 0, 0 }, status = 5 }, new { index = 1, type = "", color = new[] { 0, 0, 0 }, status = 0 } } },
        new { id = 1, slots = new object[] { new { index = 2, type = "PETG", color = new[] { 255, 255, 255 }, status = 5 } } },
    ];

    [Fact]
    public async Task Queued_multi_colour_job_uploads_and_starts_with_the_ace_mapping()
    {
        await using var run = await Run.StartAsync(Ace);
        var job = await run.AddAsync("two.gcode", TwoColours);

        var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);

        var upload = Assert.Single(run.Printer.Uploads);
        Assert.Equal("two.gcode", upload.FileName);
        Assert.Contains("filament_colour = #FF0000;#FFFFFF", Encoding.UTF8.GetString(upload.Content));
        Assert.StartsWith("; THUMBNAIL_BLOCK_START\n; thumbnail begin 230x110 ", Encoding.UTF8.GetString(upload.Content));   // #56
        var data = start.GetProperty("data");
        Assert.Equal("two.gcode", data.GetProperty("filename").GetString());
        var mapping = data.GetProperty("ams_settings").GetProperty("ams_box_mapping").EnumerateArray()
            .Select(entry => (entry.GetProperty("paint_index").GetInt32(), entry.GetProperty("ams_index").GetInt32(),
                entry.GetProperty("material_type").GetString()))
            .ToArray();
        Assert.Equal([(0, 0, "PLA"), (1, 6, "PETG")], mapping);   // unit 1 slot 2 -> 1 * 4 + 2
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Starting);
    }

    [Fact]
    public async Task A_job_that_needs_more_than_the_loaded_spool_waits_until_accepted()
    {
        object[] low = [new { id = 0, loaded_slot = 0, slots = new object[] { new { index = 0, type = "PLA", color = new[] { 255, 0, 0 }, status = 5, consumables_percent = 1 } } }];
        await using var run = await Run.StartAsync(low);
        var job = await run.AddAsync("big.gcode", OneColour.Replace("; filament_type", "; filament used [g] = 240\n; filament_type"));

        await Task.Delay(TimeSpan.FromSeconds(3), run.Timeout);
        Assert.Empty(run.Printer.Uploads);
        Assert.Equal(QueueJobStatus.Queued, run.Queue.Find(job.Id)!.Status);
        Assert.Contains("needs 240 g", run.Queue.View().FilamentShortages![job.Id]);

        Assert.True(run.Queue.AcceptLowFilament(job.Id));
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        Assert.Single(run.Printer.Uploads);
    }

    [Fact]
    public async Task The_connection_test_names_the_model_or_the_problem()
    {
        await using var run = await Run.StartAsync(Ace);
        Assert.Equal(("Anycubic Kobra 3 Max", null), await LanCredentialDiscovery.TestAsync("127.0.0.1", run.Timeout));
        Assert.Contains("not an IP address", (await LanCredentialDiscovery.TestAsync("http://x/", run.Timeout)).Error);
        Assert.Contains("not an IP address", (await LanCredentialDiscovery.TestAsync("", run.Timeout)).Error);
        LanCredentialDiscovery.InfoPort = 1;   // nothing listens here
        Assert.Contains("No printer answers", (await LanCredentialDiscovery.TestAsync("127.0.0.1", run.Timeout)).Error);
    }

    [Fact]
    public async Task Setting_a_slot_sends_its_material_and_colour()
    {
        await using var run = await Run.StartAsync(Ace);
        Assert.True(await run.Mqtt.SendSlotInfoAsync(1, 2, "PLA SILK", "#0B359A", run.Timeout));

        var command = await run.Printer.WaitForCommandAsync("/multiColorBox", payload => payload.GetProperty("action").GetString() == "setInfo", run.Timeout);
        Assert.Equal("""{"multi_color_box":[{"id":1,"slots":[{"index":2,"type":"PLA SILK","color":[11,53,154]}]}]}""", command.GetProperty("data").GetRawText());
    }

    [Fact]
    public async Task Axis_movement_requires_idle_and_waits_for_the_matching_completion()
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.State = "paused";
        while (run.State.State != "paused") await Task.Delay(50, run.Timeout);
        Assert.False(run.State.Snapshot().CanMove);
        Assert.Null(await run.Mqtt.SendAxisMoveAsync(run.Profile.Id, 3, 0, 5));

        run.Printer.State = "free";
        while (!run.State.Snapshot().CanMove) await Task.Delay(50, run.Timeout);
        Assert.Null(await run.Mqtt.SendAxisMoveAsync("another-printer", 3, 0, 5));
        Assert.DoesNotContain(run.Printer.Commands, command => command.Topic.EndsWith("/axis"));

        var move = run.Mqtt.SendAxisMoveAsync(run.Profile.Id, 3, 0, 5);
        var command = await run.Printer.WaitForCommandAsync("/axis", null, run.Timeout);
        Assert.Equal("move", command.GetProperty("action").GetString());
        Assert.Equal("""{"axis":3,"move_type":0,"distance":5}""", command.GetProperty("data").GetRawText());
        var msgid = command.GetProperty("msgid").GetString();
        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "moving", msgid });
        while (run.State.Snapshot().Raw.GetValueOrDefault("axis").ValueKind == JsonValueKind.Undefined)
            await Task.Delay(50, run.Timeout);
        Assert.False(move.IsCompleted);

        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "done", msgid });
        var reply = await move.WaitAsync(run.Timeout);
        Assert.Equal("done", reply?.GetProperty("state").GetString());
    }

    [Fact]
    public async Task The_queue_starts_no_print_while_the_app_moves_the_printer()
    {
        await using var run = await Run.StartAsync(Ace);
        Assert.True(run.Mqtt.MotionLock.Wait(0, run.Timeout));   // e.g. the camera calibration
        try
        {
            await run.AddAsync("one.gcode", OneColour);
            await Task.Delay(TimeSpan.FromSeconds(5), run.Timeout);
            Assert.DoesNotContain(run.Printer.Commands, command => command.Topic.EndsWith("/print") && IsStart(command.Payload));
        }
        finally
        {
            run.Mqtt.MotionLock.Release();
        }
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
    }

    [Fact]
    public async Task Home_all_homes_x_and_y_then_z()
    {
        await using var run = await Run.StartAsync(Ace);
        while (!run.State.Snapshot().CanMove) await Task.Delay(50, run.Timeout);

        var home = run.Mqtt.SendHomeAllAsync(run.Profile.Id);
        var xy = await run.Printer.WaitForCommandAsync("/axis", IsHome(4), run.Timeout);
        Assert.Equal("""{"axis":4,"move_type":2,"distance":0}""", xy.GetProperty("data").GetRawText());
        await Task.Delay(300, run.Timeout);
        Assert.DoesNotContain(run.Printer.Commands, command => command.Topic.EndsWith("/axis") && IsHome(3)(command.Payload));

        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "done", msgid = xy.GetProperty("msgid").GetString() });
        var z = await run.Printer.WaitForCommandAsync("/axis", IsHome(3), run.Timeout);
        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "done", msgid = z.GetProperty("msgid").GetString() });
        Assert.True(MqttMonitorService.MoveSucceeded(await home.WaitAsync(run.Timeout)));
    }

    [Fact]
    public async Task A_move_finishes_on_the_printers_report_even_with_its_own_msgid()
    {
        // As captured on a real S1 Max (12/12/2026): the finished report carries the firmware's msgid.
        await using var run = await Run.StartAsync(Ace);
        while (!run.State.Snapshot().CanMove) await Task.Delay(50, run.Timeout);

        var home = run.Mqtt.SendHomeAllAsync(run.Profile.Id);
        var xy = await run.Printer.WaitForCommandAsync("/axis", IsHome(4), run.Timeout);
        await run.Printer.ReportAsync("axis", new { type = "axis", action = "query", state = "done", msgid = Guid.NewGuid().ToString() });
        await Task.Delay(300, run.Timeout);
        Assert.False(home.IsCompleted);   // a position report is not the end of the move

        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "done", msg = "done", msgid = Guid.NewGuid().ToString() });
        var z = await run.Printer.WaitForCommandAsync("/axis", IsHome(3), run.Timeout);
        Assert.NotEqual(xy.GetProperty("msgid").GetString(), z.GetProperty("msgid").GetString());
        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "done", msg = "done", msgid = Guid.NewGuid().ToString() });
        Assert.True(MqttMonitorService.MoveSucceeded(await home.WaitAsync(TimeSpan.FromSeconds(10), run.Timeout)));
    }

    [Fact]
    public async Task Home_all_does_not_home_z_when_x_and_y_fail()
    {
        await using var run = await Run.StartAsync(Ace);
        while (!run.State.Snapshot().CanMove) await Task.Delay(50, run.Timeout);

        var home = run.Mqtt.SendHomeAllAsync(run.Profile.Id);
        var xy = await run.Printer.WaitForCommandAsync("/axis", IsHome(4), run.Timeout);
        await run.Printer.ReportAsync("axis", new { type = "axis", action = "move", state = "failed", msgid = xy.GetProperty("msgid").GetString() });
        Assert.False(MqttMonitorService.MoveSucceeded(await home.WaitAsync(run.Timeout)));
        await Task.Delay(500, run.Timeout);
        Assert.DoesNotContain(run.Printer.Commands, command => command.Topic.EndsWith("/axis") && IsHome(3)(command.Payload));
    }

    private static Func<JsonElement, bool> IsHome(int axis) => payload =>
        payload.GetProperty("action").GetString() == "move" &&
        payload.GetProperty("data").GetProperty("axis").GetInt32() == axis &&
        payload.GetProperty("data").GetProperty("move_type").GetInt32() == 2;

    [Fact]
    public async Task Single_colour_job_starts_without_a_mapping()
    {
        await using var run = await Run.StartAsync(Ace);
        await run.AddAsync("one.gcode", OneColour);

        var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        Assert.False(start.GetProperty("data").TryGetProperty("ams_settings", out _));
        Assert.False(start.GetProperty("data").TryGetProperty("task_settings", out _));
    }

    [Fact]
    public async Task Start_options_from_the_job_and_the_printer_defaults_go_with_the_start()
    {
        await using var run = await Run.StartAsync(Ace, new PrintStartOptions(AutoLeveling: true, DryFirst: true));
        var job = await run.AddAsync("one.gcode", OneColour, startOptions: new PrintStartOptions(AutoLeveling: false, FlowCalibration: true));

        var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        Assert.Equal("""{"auto_leveling":0,"flow_calibration":1,"dry_mode":2}""",
            start.GetProperty("data").GetProperty("task_settings").GetRawText());
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Starting);
    }

    [Fact]
    public async Task A_job_queued_while_busy_keeps_its_options_and_dries_only_during_its_own_print()
    {
        object[] units = [new { id = 0, model_id = 40002, slots = new[] { new { index = 0, type = "PETG", status = 5 } },
            drying_status = new { status = 0 } }];
        await using var run = await Run.StartAsync(units, new PrintStartOptions(DryFirst: true));
        run.Printer.State = "printing";
        while (run.State.State != "printing") await Task.Delay(50, run.Timeout);

        var options = new PrintStartOptions(AutoLeveling: false, FlowCalibration: true, DryDuring: true,
            DryingPreset: "ASA", DryingMinutes: 90);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(OneColour));
        var job = await run.Queue.AddForPrinterAsync(run.Profile, "later.gcode", content, run.Timeout, startOptions: options);
        Assert.Equal(QueueJobStatus.Queued, job.Status);
        Assert.Equal(options, job.StartOptions);
        Assert.False(run.Queue.ConfirmPlateClear());
        Assert.Empty(run.Printer.Uploads);
        Assert.DoesNotContain(run.Printer.Commands, command => IsDry(command.Payload));

        run.Printer.State = "finished";
        while (run.State.State != "finished") await Task.Delay(50, run.Timeout);
        Assert.True(run.Queue.ConfirmPlateClear());
        var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        Assert.Equal("""{"auto_leveling":0,"flow_calibration":1,"dry_mode":0}""",
            start.GetProperty("data").GetProperty("task_settings").GetRawText());
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Starting);

        run.Printer.State = "preheating";
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Printing);
        Assert.DoesNotContain(run.Printer.Commands, command => IsDry(command.Payload));
        run.Printer.State = "printing";
        var dry = await run.Printer.WaitForCommandAsync("/multiColorBox", IsDry, run.Timeout);
        var box = dry.GetProperty("data").GetProperty("multi_color_box")[0];
        Assert.Equal(0, box.GetProperty("id").GetInt32());
        var drying = box.GetProperty("drying_status");
        Assert.Equal(65, drying.GetProperty("target_temp").GetInt32());
        Assert.Equal(90, drying.GetProperty("duration").GetInt32());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Before_print_uses_the_requested_drying_cycle_and_blocks_an_early_stop(bool stoppedEarly)
    {
        static object[] Units(int status) => [new
        {
            id = 0,
            model_id = 40001,
            slots = new[] { new { index = 0, type = "PETG", status = 5 } },
            drying_status = new { status, target_temp = 55, duration = 90 },
        }];
        var clock = new DryingClock();
        await using var run = await Run.StartAsync(Units(0), clock: clock);
        var options = new PrintStartOptions(DryFirst: true, DryingPreset: "ASA", DryingMinutes: 90);
        var job = await run.AddAsync("dry-first.gcode", OneColour, startOptions: options);
        var command = await run.Printer.WaitForCommandAsync("/multiColorBox", IsDry, run.Timeout);
        var drying = command.GetProperty("data").GetProperty("multi_color_box")[0].GetProperty("drying_status");
        Assert.Equal(55, drying.GetProperty("target_temp").GetInt32());
        Assert.Equal(90, drying.GetProperty("duration").GetInt32());
        Assert.Empty(run.Printer.Uploads);

        run.Printer.AceBoxes = Units(1);
        while (run.Queue.Find(job.Id)?.PrePrintDrying?.Boxes[0].Started != true)
            await Task.Delay(50, run.Timeout);
        Assert.Empty(run.Printer.Uploads);
        if (!stoppedEarly) clock.Advance(90);
        run.Printer.AceBoxes = Units(0);

        if (stoppedEarly)
        {
            await run.WaitForStatusAsync(job.Id, QueueJobStatus.Failed);
            Assert.Empty(run.Printer.Uploads);
            Assert.Contains("stopped before the drying time", job.Error);
        }
        else
        {
            var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
            Assert.Equal(0, start.GetProperty("data").GetProperty("task_settings").GetProperty("dry_mode").GetInt32());
        }
    }

    [Fact]
    public async Task A_start_refused_for_an_old_task_keeps_the_job_and_a_retry_starts_it()
    {
        await using var run = await Run.StartAsync(Ace);
        var job = await run.AddAsync("one.gcode", OneColour);
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        // As captured on a real S1 Max (23/12/2026).
        await run.Printer.ReportAsync("print", new
        {
            type = "print", action = "start", state = "failed", code = 10101, msg = "已存在打印任务", data = new { taskid = "-1" },
        });

        while (!run.Queue.View().Paused) await Task.Delay(50, run.Timeout);
        Assert.Equal(QueueJobStatus.Queued, job.Status);
        Assert.Contains("10101", job.Error);

        // The old refusal must not count against the next attempt.
        run.Printer.Commands.Clear();
        Assert.True(run.Queue.SetPaused(false));
        Assert.True(run.Queue.ConfirmPlateClear());
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Starting);
        run.Printer.State = "printing";
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Printing);
        Assert.Null(job.Error);
    }

    [Fact]
    public async Task A_stopped_print_that_the_printer_still_lists_ends_the_job_and_pauses_the_queue()
    {
        await using var run = await Run.StartAsync(Ace);
        var job = await run.AddAsync("one.gcode", OneColour);
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        run.Printer.PrinterStatus = "busy";
        run.Printer.State = "printing";
        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Printing);

        Assert.True(await run.Mqtt.SendPrintCommandAsync("stop", run.Timeout));
        Assert.Equal("waiting", run.State.Snapshot().StopStatus);
        // As on a real S1 Max (23/12/2026): the printer is free and cold, its project keeps printing.
        await run.Printer.ReportAsync("tempature", new { type = "tempature", data = new { target_hotbed_temp = 0, target_nozzle_temp = 0 } });
        run.Printer.PrinterStatus = "free";

        await run.WaitForStatusAsync(job.Id, QueueJobStatus.Failed);
        Assert.True(run.Queue.View().Paused);
        Assert.NotNull(run.Queue.View().StuckTask);
        Assert.Null(run.State.Snapshot().StopStatus);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task Print_commands_name_the_running_print(string action)
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.TaskId = -72;
        run.Printer.State = "printing";
        while (run.State.TaskId != "-72") await Task.Delay(50, run.Timeout);

        Assert.True(await run.Mqtt.SendPrintCommandAsync(action, run.Timeout));
        var command = await run.Printer.WaitForCommandAsync("/print", payload => payload.GetProperty("action").GetString() == action, run.Timeout);
        Assert.Equal("""{"taskid":"-72"}""", command.GetProperty("data").GetRawText());   // text, as Slicer Next sends it
    }

    [Fact]
    public async Task Temperature_fan_and_speed_change_during_a_print()
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.TaskId = -515;
        run.Printer.State = "printing";
        while (run.State.TaskId != "-515") await Task.Delay(50, run.Timeout);

        Assert.Equal(PrintSettingsOutcome.Confirmed, await run.Mqtt.SendPrintSettingsAsync(new PrintSettings(240, 75, 60, 3), run.Timeout));
        Assert.Equal((240, 75, 60, 3), (run.Printer.NozzleTarget, run.Printer.BedTarget, run.Printer.FanSpeed, run.Printer.SpeedMode ?? 0));
        Assert.Equal((240, 75, 60, 3), (run.State.NozzleTargetTemp ?? 0, run.State.BedTargetTemp ?? 0, run.State.FanSpeedPct ?? 0, run.State.PrintSpeedMode ?? 0));
    }

    [Fact]
    public async Task Temperature_and_fan_change_without_a_print_but_the_speed_does_not()
    {
        await using var run = await Run.StartAsync(Ace);

        Assert.Equal(PrintSettingsOutcome.Confirmed, await run.Mqtt.SendPrintSettingsAsync(new PrintSettings(200, 60, 30), run.Timeout));
        Assert.Equal((200, 60, 30), (run.Printer.NozzleTarget, run.Printer.BedTarget, run.Printer.FanSpeed));
        Assert.Equal(PrintSettingsOutcome.NoPrint, await run.Mqtt.SendPrintSettingsAsync(new PrintSettings(SpeedMode: 3), run.Timeout));
    }

    [Theory]
    [InlineData(30, 75, 75)]    // an S1 Max counts the chamber fan in percent
    [InlineData(1, 75, 3)]      // others have levels 0 to 3
    public async Task Every_fan_can_be_set(int reportedLevel, int percent, int sent)
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.BoxFanLevel = reportedLevel;
        while (run.State.BoxFanLevel != reportedLevel) await Task.Delay(50, run.Timeout);

        Assert.Equal(PrintSettingsOutcome.Confirmed, await run.Mqtt.SendPrintSettingsAsync(new PrintSettings(Fan: 20, AuxFan: 40, BoxFan: percent), run.Timeout));
        Assert.Equal((20, 40, sent), (run.Printer.FanSpeed, run.Printer.AuxFanSpeed, run.Printer.BoxFanLevel));
        Assert.All(run.Printer.Commands.Where(c => c.Topic.EndsWith("/fan") && c.Payload.GetProperty("action").GetString() == "setSpeed"),
            command => Assert.Single(command.Payload.GetProperty("data").EnumerateObject()));
    }

    [Fact]
    public async Task Light_and_run_out_refill_are_only_done_when_the_printer_says_so()
    {
        await using var run = await Run.StartAsync(Ace);
        Assert.Equal(PrintSettingsOutcome.Confirmed, await run.Mqtt.SetLightAsync(2, true, 100, run.Timeout));
        Assert.Equal(PrintSettingsOutcome.Confirmed, await run.Mqtt.SetAutoFeedAsync(1, true, run.Timeout));
        Assert.True(run.State.AceBoxes[1].AutoFeed);
        Assert.Null(run.State.AceBoxes[0].AutoFeed);
        Assert.Equal("PETG", run.State.AceBoxes[1].Slots![0].Type);

        run.Printer.Deaf = true;
        run.Mqtt.SettingsTimeout = TimeSpan.FromSeconds(1);
        Assert.Equal(PrintSettingsOutcome.Unconfirmed, await run.Mqtt.SetLightAsync(2, false, 100, run.Timeout));
        Assert.Equal(PrintSettingsOutcome.Unconfirmed, await run.Mqtt.SetAutoFeedAsync(1, false, run.Timeout));
    }

    private const string ThreeObjects = "EXCLUDE_OBJECT_DEFINE NAME=a.stl_id_0_copy_0 POLYGON=[[0,0],[9,0],[9,9]]\n" +
        "EXCLUDE_OBJECT_DEFINE NAME=a.stl_id_0_copy_1 POLYGON=[[20,0],[29,0],[29,9]]\n" +
        "EXCLUDE_OBJECT_DEFINE NAME=b.stl_id_1_copy_0 POLYGON=[[40,0],[49,0],[49,9]]\n" + OneColour;

    private static async Task<ObjectSkipping> PrintThreeObjectsAsync(Run run)
    {
        await run.AddAsync("three.gcode", ThreeObjects);
        await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        (run.Printer.TaskId, run.Printer.Filename, run.Printer.State) = (-7, "three.gcode", "printing");
        while (run.State.TaskId != "-7" || run.State.State != "printing" || run.State.Filename != "three.gcode") await Task.Delay(50, run.Timeout);
        return new ObjectSkipping(run.Mqtt, run.State, run.Queue) { Timeout = TimeSpan.FromSeconds(1) };
    }

    [Fact]
    public async Task Skips_an_object_and_keeps_the_ones_skipped_before()
    {
        await using var run = await Run.StartAsync(Ace);
        var skipping = await PrintThreeObjectsAsync(run);
        run.Printer.Skipped = ["b.stl_id_1_copy_0"];      // on the printer's own screen

        var view = await skipping.ViewAsync(run.Timeout);
        Assert.Equal([("a (1)", false), ("a (2)", false), ("b", true)], view.Objects.Select(item => (item.Label, item.Skipped)));

        Assert.Null((await skipping.SkipAsync(view.Print, ["a.stl_id_0_copy_1"], run.Timeout)).Error);
        Assert.Equal(["b.stl_id_1_copy_0", "a.stl_id_0_copy_1"], run.Printer.Skipped);
    }

    [Fact]
    public async Task Skipping_is_refused_when_it_would_hit_something_else()
    {
        await using var run = await Run.StartAsync(Ace);
        var skipping = await PrintThreeObjectsAsync(run);

        Assert.Equal(409, (await skipping.SkipAsync("-6", ["b.stl_id_1_copy_0"], run.Timeout)).Status);      // an earlier print
        Assert.Equal(400, (await skipping.SkipAsync("-7", ["other"], run.Timeout)).Status);
        Assert.Equal(400, (await skipping.SkipAsync("-7", ["a.stl_id_0_copy_0", "a.stl_id_0_copy_1", "b.stl_id_1_copy_0"], run.Timeout)).Status);
        Assert.DoesNotContain(run.Printer.Commands, c => c.Topic.EndsWith("/skip") && c.Payload.GetProperty("action").GetString() == "start");

        run.Printer.Deaf = true;
        Assert.Equal(504, (await skipping.SkipAsync("-7", ["b.stl_id_1_copy_0"], run.Timeout)).Status);
    }

    private static async Task<PrinterChores> IdleAsync(Run run)
    {
        while (!run.State.CanMove || run.State.AceBoxes.Count == 0) await Task.Delay(50, run.Timeout);
        run.Mqtt.SettingsTimeout = TimeSpan.FromSeconds(1);
        return new PrinterChores(run.Mqtt, run.State, run.Queue);
    }

    [Fact]
    public async Task Loads_filament_and_starts_nothing_else_meanwhile()
    {
        await using var run = await Run.StartAsync(Ace);
        var chores = await IdleAsync(run);
        Assert.Equal(400, (await chores.FeedAsync(0, 9, "load", run.Timeout)).Status);
        Assert.Equal(400, (await chores.FeedAsync(0, 0, "cancel", run.Timeout)).Status);

        Assert.Null((await chores.FeedAsync(0, 0, "load", run.Timeout)).Error);
        Assert.Equal((0, 1), run.Printer.Feeding);
        Assert.True(run.Mqtt.Moving);
        Assert.Equal("heating", run.State.Feed?.Step);
        Assert.Equal(409, (await chores.CalibrateAsync(["auto_leveling"], run.Timeout)).Status);
    }

    [Fact]
    public async Task Loading_that_fails_or_gets_no_answer_says_so()
    {
        await using var run = await Run.StartAsync(Ace);
        var chores = await IdleAsync(run);
        run.Printer.FeedCode = 10110;
        Assert.Contains("10110", (await chores.FeedAsync(0, 0, "load", run.Timeout)).Error);
        Assert.False(run.Mqtt.Moving);
        run.Printer.Deaf = true;
        Assert.Equal(504, (await chores.CalibrateAsync(["auto_leveling"], run.Timeout)).Status);
    }

    [Fact]
    public async Task Calibrates_an_idle_printer()
    {
        await using var run = await Run.StartAsync(Ace);
        var chores = await IdleAsync(run);
        Assert.Equal(400, (await chores.CalibrateAsync(["format_disk"], run.Timeout)).Status);
        Assert.Null((await chores.CalibrateAsync(["pid_calibration", "auto_leveling"], run.Timeout)).Error);
        Assert.Equal(("running", "auto_leveling"), (run.State.Calibration?.Status, run.State.Calibration?.Item));
        Assert.True(run.Mqtt.Moving);
        run.Printer.Calibration = new { status = "completed", results = new[] { new { item = "auto_leveling", state = "completed", error_msg = "" } } };
        while (run.State.Calibration?.Status != "completed") await Task.Delay(50, run.Timeout);
        Assert.False(run.Mqtt.Moving);
    }

    // As an S1 Max does (live 26/12/2026): its features lack calibration_support and it never answers.
    [Fact]
    public async Task A_printer_that_cannot_be_calibrated_is_not_asked_to()
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.CanCalibrate = false;
        var chores = await IdleAsync(run);
        while (run.State.CanCalibrate != false) await Task.Delay(50, run.Timeout);
        Assert.Contains("own screen", (await chores.CalibrateAsync(["auto_leveling"], run.Timeout)).Error);
        Assert.DoesNotContain(run.Printer.Commands, c => c.Topic.EndsWith("/calibration") && c.Payload.GetProperty("action").GetString() == "start");
    }

    [Fact]
    public async Task A_change_the_printer_ignores_is_not_reported_as_done()
    {
        await using var run = await Run.StartAsync(Ace);
        run.Printer.State = "paused";     // the simulated printer only takes changes while printing
        while (run.State.State != "paused") await Task.Delay(50, run.Timeout);
        run.Mqtt.SettingsTimeout = TimeSpan.FromSeconds(1);

        Assert.Equal(PrintSettingsOutcome.Unconfirmed, await run.Mqtt.SendPrintSettingsAsync(new PrintSettings(SpeedMode: 1), run.Timeout));
    }

    [Fact]
    public async Task A_file_on_the_printer_starts_with_the_chosen_options()
    {
        await using var run = await Run.StartAsync(Ace, new PrintStartOptions(AutoLeveling: true, FlowCalibration: true));

        Assert.True(await run.Queue.StartStoredFileAsync("cube.gcode", "/", new PrintStartOptions(FlowCalibration: false, DryFirst: true), run.Timeout));

        var start = await run.Printer.WaitForCommandAsync("/print", IsStart, run.Timeout);
        Assert.Equal("""{"auto_leveling":1,"flow_calibration":0,"dry_mode":2}""", start.GetProperty("data").GetProperty("task_settings").GetRawText());
    }

    [Fact]
    public async Task Drying_during_a_print_from_the_printers_storage_starts_once_it_prints()
    {
        object[] units = [new { id = 0, model_id = 40002, slots = new[] { new { index = 0, type = "PETG", status = 5 } },
            drying_status = new { status = 0 } }];
        await using var run = await Run.StartAsync(units);
        Assert.True(await run.Queue.StartStoredFileAsync("cube.gcode", "/", new PrintStartOptions(DryDuring: true), run.Timeout));
        await Task.Delay(2500, run.Timeout);
        Assert.DoesNotContain(run.Printer.Commands, command => IsDry(command.Payload));

        run.Printer.Filename = "cube.gcode";
        run.Printer.State = "printing";
        await run.Printer.WaitForCommandAsync("/multiColorBox", IsDry, run.Timeout);
    }

    [Fact]
    public async Task Start_to_an_empty_slot_is_refused_before_uploading()
    {
        await using var run = await Run.StartAsync(Ace);
        var job = await run.AddAsync("two.gcode", TwoColours, [new SlotAssignment(0, 0, 1), new SlotAssignment(1, 1, 2)]);

        var failed = await run.WaitForStatusAsync(job.Id, QueueJobStatus.Failed);
        Assert.Equal("ACE 1 slot 2 is empty.", failed.Error);
        Assert.Empty(run.Printer.Uploads);
        Assert.DoesNotContain(run.Printer.Commands, command => command.Topic.EndsWith("/print") && IsStart(command.Payload));
    }

    private static bool IsStart(JsonElement payload) =>
        payload.TryGetProperty("action", out var action) && action.GetString() == "start";

    private static bool IsDry(JsonElement payload) =>
        payload.TryGetProperty("action", out var action) && action.GetString() == "setDry";

    private sealed class Run : IAsyncDisposable
    {
        private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(60));
        public required FakePrinter Printer { get; init; }
        public required PrinterProfile Profile { get; init; }
        public required PrinterState State { get; init; }
        public required MqttMonitorService Mqtt { get; init; }
        public required PrintQueueService Queue { get; init; }
        public CancellationToken Timeout => _limit.Token;

        public static async Task<Run> StartAsync(object[] ace, PrintStartOptions? startDefaults = null, TimeProvider? clock = null)
        {
            var printer = await FakePrinter.StartAsync();
            printer.AceBoxes = ace;
            LanCredentialDiscovery.InfoPort = printer.HttpPort;
            // A printer id of its own, so jobs other tests left in the shared data directory don't count.
            var profile = new PrinterProfile("fake-" + Guid.NewGuid().ToString("N")[..8], "Fake printer", "127.0.0.1", StartOptions: startDefaults);
            var settings = new AppSettings { Printers = [profile], ActivePrinterId = profile.Id };
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["QueryIntervalSeconds"] = "1" }).Build();
            var state = new PrinterState();
            var mqtt = new MqttMonitorService(state, settings, configuration, NullLogger<MqttMonitorService>.Instance);
            var queue = new PrintQueueService(state, settings, mqtt, NullLogger<PrintQueueService>.Instance, clock);
            var run = new Run { Printer = printer, Profile = profile, State = state, Mqtt = mqtt, Queue = queue };
            await mqtt.StartAsync(CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (state.ConnectionStatus != "connected" || state.FileUploadUrl == null || state.AceBoxes.Count == 0)
            {
                if (DateTime.UtcNow > deadline)
                    Assert.Fail($"Not connected to the fake printer: status {state.ConnectionStatus}, error {state.Error}, " +
                        $"upload {state.FileUploadUrl}, ACE units {state.AceBoxes.Count}, commands {printer.Commands.Count}");
                await Task.Delay(50, run.Timeout);
            }
            await queue.StartAsync(CancellationToken.None);
            return run;
        }

        public async Task<QueueJob> AddAsync(string name, string gcode, List<SlotAssignment>? mapping = null, PrintStartOptions? startOptions = null)
        {
            using var content = new MemoryStream(Encoding.UTF8.GetBytes(gcode));
            var job = await Queue.AddForPrinterAsync(Profile, name, content, Timeout, startOptions: startOptions);
            if (mapping != null) Assert.True(Queue.SetSlotMapping(job.Id, mapping));
            Assert.True(Queue.ConfirmPlateClear());
            return job;
        }

        public async Task<QueueJob> WaitForStatusAsync(string id, QueueJobStatus status)
        {
            while (Queue.Find(id) is not { } job || job.Status != status) await Task.Delay(50, Timeout);
            return Queue.Find(id)!;
        }

        public async ValueTask DisposeAsync()
        {
            await Queue.StopAsync(CancellationToken.None);
            await Mqtt.StopAsync(CancellationToken.None);
            Queue.Dispose();
            Mqtt.Dispose();
            await Printer.DisposeAsync();
            LanCredentialDiscovery.InfoPort = 18910;
            _limit.Dispose();
        }
    }

    private sealed class DryingClock : TimeProvider
    {
        private int _minutes;
        public void Advance(int minutes) => Interlocked.Add(ref _minutes, minutes);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(Volatile.Read(ref _minutes));
    }
}

[CollectionDefinition(nameof(FakePrinterTests), DisableParallelization = true)]
public class FakePrinterCollection;
