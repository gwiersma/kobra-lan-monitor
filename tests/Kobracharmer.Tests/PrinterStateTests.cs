using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class PrinterStateTests
{
    private const string InfoReport = """
        {"type":"info","action":"report","state":"done","code":200,"data":{
          "state":"PRINTER",
          "project":{"state":"PROJECT","progress":0,"curr_layer":0,"total_layers":461,
                     "remain_time":61,"print_time":0,"filename":"vlinderstandaard_y15.gcode"}}}
        """;

    private const string TemperatureReport = """
        {"type":"tempature","action":"query","data":{"target_hotbed_temp":TARGET,"target_nozzle_temp":TARGET}}
        """;

    private static PrinterState Info(string printerState, string projectState, int target = 0)
    {
        using var temperatures = JsonDocument.Parse(TemperatureReport.Replace("TARGET", target.ToString()));
        using var report = JsonDocument.Parse(InfoReport.Replace("PRINTER", printerState).Replace("PROJECT", projectState));
        var state = new PrinterState { ConnectionStatus = "connected" };
        state.ApplyMessage("tempature", temperatures.RootElement);
        state.ApplyMessage("info", report.RootElement);
        return state;
    }

    [Fact]
    public void A_free_printer_is_not_preheating_a_stopped_project()
    {
        // Live 08/12/2026: a print stopped while preheating kept its project state.
        var state = Info("free", "preheating");
        Assert.Equal("free", state.State);
        Assert.True(state.Snapshot().CanMove);
        Assert.Equal("vlinderstandaard_y15.gcode", state.StuckTask);

        using var cleared = JsonDocument.Parse("""{"type":"info","data":{"state":"free","project":null}}""");
        state.ApplyMessage("info", cleared.RootElement);
        Assert.Null(state.StuckTask);
    }

    [Theory]
    [InlineData("free", 0, true)]
    [InlineData("busy", 0, false)]
    [InlineData("free", 60, false)]
    public void A_stopped_print_that_stays_printing_is_free_after_a_few_reports(string printer, int target, bool stopped)
    {
        // Live 23/12/2026: stopped at 2%, the project kept saying printing.
        var state = Info(printer, "printing", target);
        using var report = JsonDocument.Parse(InfoReport.Replace("PRINTER", printer).Replace("PROJECT", "printing"));
        for (var i = 2; i < PrinterState.StoppedPrintReports; i++) state.ApplyMessage("info", report.RootElement);
        Assert.Equal("printing", state.State);
        Assert.Null(state.StuckTask);

        state.ApplyMessage("info", report.RootElement);
        Assert.Equal(stopped ? "free" : "printing", state.State);
        Assert.Equal(stopped ? "vlinderstandaard_y15.gcode" : null, state.StuckTask);
    }

    private static void Apply(PrinterState state, string json, int times = 1)
    {
        using var report = JsonDocument.Parse(json);
        for (var i = 0; i < times; i++) state.ApplyMessage("info", report.RootElement);
    }

    private static string Report(string printer, string project) => InfoReport.Replace("PRINTER", printer).Replace("PROJECT", project);

    [Fact]
    public void The_print_speed_comes_from_the_info_report()
    {
        var state = Info("busy", "printing");
        Apply(state, """{"data":{"state":"busy","print_speed_mode":3,"project":{"state":"printing","print_speed_mode":3}}}""");
        Assert.Equal(3, state.PrintSpeedMode);
        Apply(state, """{"data":{"state":"busy","project":{"state":"printing"}}}""");
        Assert.Equal(3, state.PrintSpeedMode);        // not mentioned: unchanged
        Apply(state, """{"data":{"state":"busy","print_speed_mode":null,"project":{"state":"printing","print_speed_mode":null}}}""");
        Assert.Null(state.PrintSpeedMode);            // a new print without a choice
    }

    [Theory]
    [InlineData("printing")]
    [InlineData("paused")]
    [InlineData("nozzle_purging")]
    public void Changing_a_setting_does_not_change_what_the_printer_is_doing(string doing)
    {
        // Live 25/12/2026: the project says "updated" for a moment after a new speed.
        var state = Info("busy", doing);
        Apply(state, Report("busy", "updated"));
        Assert.Equal(doing, state.State);
        Assert.Equal("printing", Info("busy", "updated").State);
    }

    [Fact]
    public void A_print_that_still_makes_progress_is_never_a_leftover()
    {
        var state = Info("free", "printing");
        for (var minute = 1; minute < 20; minute++)
        {
            Apply(state, Report("free", "printing").Replace("\"print_time\":0", $"\"print_time\":{minute}"), 3);
            Assert.Equal("printing", state.State);
        }
    }

    [Fact]
    public void A_new_print_after_a_leftover_is_busy_at_once()
    {
        var state = Info("free", "printing");
        Apply(state, Report("free", "printing"), 5);
        Assert.Equal("free", state.State);

        Apply(state, Report("free", "printing").Replace("vlinderstandaard_y15", "next"));
        Assert.Equal("printing", state.State);
        Assert.Null(state.StuckTask);
    }

    [Fact]
    public void A_printer_without_a_project_does_not_keep_printing()
    {
        // E.g. after the printer was turned off and on while a job ran.
        const string none = """{"type":"info","data":{"state":"free","project":null}}""";
        var state = Info("busy", "printing");
        Apply(state, none, PrinterState.StoppedPrintReports - 2);
        Assert.Equal("printing", state.State);
        Apply(state, none, 2);
        Assert.Equal("free", state.State);
        Assert.Null(state.StuckTask);

        var finished = Info("free", "finished");
        Apply(finished, none, 10);
        Assert.Equal("finished", finished.State);   // the queue still has to see this one
    }

    [Fact]
    public void A_paused_leftover_only_counts_after_a_stop()
    {
        var state = Info("free", "paused");
        Apply(state, Report("free", "paused"), 10);
        Assert.Equal("paused", state.State);

        state.StopRequested(DateTimeOffset.UtcNow);
        Apply(state, Report("free", "paused"), PrinterState.StoppedPrintReports);
        Assert.Equal("free", state.State);
        Assert.False(string.IsNullOrEmpty(state.StuckTask));
    }

    [Fact]
    public void A_stop_waits_for_the_printer()
    {
        var now = new DateTimeOffset(2026, 12, 23, 14, 28, 30, TimeSpan.Zero);
        var idle = Info("free", "finished");
        idle.StopRequested(now);
        Assert.Null(idle.StopStatusAt(now));   // nothing to stop

        var state = Info("busy", "printing");
        state.StopRequested(now);
        Assert.Equal("waiting", state.StopStatusAt(now.AddSeconds(5)));
        Assert.Equal("unconfirmed", state.StopStatusAt(now.AddSeconds(31)));
        Apply(state, Report("busy", "stopping"));
        Assert.Equal("waiting", state.StopStatusAt(now.AddSeconds(78)));   // as long as a real one took
        Assert.Equal("unconfirmed", state.StopStatusAt(now.AddSeconds(181)));
        Apply(state, Report("free", "stoped"));   // the printer's spelling
        Assert.Null(state.StopStatusAt(now.AddSeconds(181)));
        Assert.Equal("stopped", state.State);
    }

    [Theory]
    [InlineData("nozzle_purging", "Purging nozzle")]
    [InlineData("auto_leveling", "Auto leveling")]
    [InlineData("printing", "Printing")]
    [InlineData("free", "Ready")]
    [InlineData("stoped", "Stopped")]
    [InlineData("some_new_state", "Some new state")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void States_have_a_readable_name(string? state, string? label) => Assert.Equal(label, PrinterStates.Label(state));

    [Theory]
    [InlineData("printing", "printing")]
    [InlineData("nozzle_purging", "step")]
    [InlineData("paused", "attention")]
    [InlineData("stopping", "attention")]
    [InlineData("free", "good")]
    [InlineData("finished", "good")]
    [InlineData("failed", "bad")]
    [InlineData("stopped", "none")]
    [InlineData("some_new_state", "none")]
    [InlineData(null, "none")]
    public void States_have_a_colour(string? state, string tone) => Assert.Equal(tone, PrinterStates.Tone(state));

    [Fact]
    public void The_snapshot_has_the_readable_name_next_to_the_printers_own()
    {
        var snapshot = Info("busy", "nozzle_purging").Snapshot();
        Assert.Equal("nozzle_purging", snapshot.State);
        Assert.Equal("Purging nozzle", snapshot.StateLabel);
    }

    [Theory]
    [InlineData("nozzle_purging")]
    [InlineData("flow_calibrating")]
    [InlineData("filament_cutting")]
    public void Steps_of_a_print_count_as_busy(string state)
    {
        Assert.True(PrinterStates.IsBusy(state));
        var queue = new PrintQueue();
        Assert.False(queue.ConfirmPlateClear("p", new PrinterObservation(true, state, true)));
    }

    [Fact]
    public void The_task_number_follows_the_print()
    {
        var state = Info("free", "finished");
        Assert.Null(state.TaskId);
        Print("""{"type":"print","action":"start","state":"printing","data":{"taskid":"-72"}}""");
        Assert.Equal("-72", state.TaskId);
        Print("""{"type":"print","action":"start","state":"failed","code":10101,"data":{"taskid":"-1"}}""");
        Assert.Equal("-72", state.TaskId);
        Apply(state, """{"type":"info","data":{"state":"busy","project":{"state":"printing","task_id":-73}}}""");
        Assert.Equal("-73", state.TaskId);
        Apply(state, """{"type":"info","data":{"state":"free","project":null}}""");
        Assert.Null(state.TaskId);

        void Print(string json)
        {
            using var report = JsonDocument.Parse(json);
            state.ApplyMessage("print", report.RootElement);
        }
    }

    [Fact]
    public void Other_project_states_are_kept()
    {
        Assert.Equal("printing", Info("busy", "printing").State);
        Assert.Equal("printing", Info("free", "printing").State);
        Assert.Equal("finished", Info("free", "finished").State);
        // A real preheat heats: stay busy even if the printer says free.
        var preheating = Info("free", "preheating", target: 60);
        Assert.Equal("preheating", preheating.State);
        Assert.False(preheating.Snapshot().CanMove);
        Assert.Null(preheating.StuckTask);
        Assert.Null(Info("free", "finished").StuckTask);
    }
}
