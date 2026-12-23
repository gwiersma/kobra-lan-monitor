using System.Text.Json;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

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
