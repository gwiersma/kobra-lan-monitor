using System.Text.Json;
using KobraLanMonitor;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace KobraLanMonitor.Tests;

public class MoonrakerTests
{
    private static PrinterState S1MaxWithAce()
    {
        using var report = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "ace-pro-s1max-no-rfid.json")));
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);
        return state;
    }

    [Fact]
    public void Ace_slots_become_orca_lanes()
    {
        var lanes = Moonraker.Lanes(S1MaxWithAce().AceBoxes);

        Assert.Equal(["lane1", "lane2", "lane3", "lane4"], lanes.Keys);
        // OrcaSlicer reads "lane" (0-based tool number), "material" and "color" per lane.
        Assert.Equal("0", lanes["lane1"].Lane);
        Assert.Equal("PETG", lanes["lane1"].Material);
        Assert.Equal("#FFFFFF", lanes["lane1"].Color);
        Assert.Equal("3", lanes["lane4"].Lane);
        Assert.Equal("PLA+", lanes["lane4"].Material);
        Assert.Equal("#212721", lanes["lane4"].Color);

        var json = JsonSerializer.SerializeToElement(lanes, JsonSerializerOptions.Web);
        Assert.Equal("ASA", json.GetProperty("lane2").GetProperty("material").GetString());
    }

    [Fact]
    public void A_second_ace_continues_the_numbering_and_empty_slots_have_no_material()
    {
        var boxes = new[]
        {
            new AceBox(1, null, null, [new FilamentSlot(0, "PLA", "#FF0000"), new FilamentSlot(1, "PETG", "#00FF00", Status: 0)],
                null, null, null, null),
        };
        var lanes = Moonraker.Lanes(boxes);
        Assert.Equal("4", lanes["lane5"].Lane);
        Assert.Equal("PLA", lanes["lane5"].Material);
        Assert.Equal("", lanes["lane6"].Material); // not ready: Orca shows it as empty
    }

    [Fact]
    public void Lanes_name_the_anycubic_preset_so_orca_does_not_pick_generic()
    {
        var lanes = Moonraker.Lanes(S1MaxWithAce().AceBoxes);
        Assert.Equal("OFo6n2pB", lanes["lane1"].FilamentId); // Anycubic PETG
        Assert.Equal("OF0yFLkY", lanes["lane2"].FilamentId); // Anycubic ASA
        Assert.Equal("OFnmp6rt", lanes["lane4"].FilamentId); // Anycubic PLA+

        var json = JsonSerializer.SerializeToElement(lanes, JsonSerializerOptions.Web);
        Assert.Equal("OFo6n2pB", json.GetProperty("lane1").GetProperty("filament_id").GetString());
    }

    [Fact]
    public void Generic_brand_or_an_unknown_material_sends_no_preset()
    {
        var generic = Moonraker.Lanes(S1MaxWithAce().AceBoxes, Moonraker.Generic);
        Assert.All(generic.Values, lane => Assert.Null(lane.FilamentId));
        var json = JsonSerializer.SerializeToElement(generic, JsonSerializerOptions.Web);
        Assert.False(json.GetProperty("lane1").TryGetProperty("filament_id", out _));

        Assert.Null(Moonraker.FilamentId("Wood", Moonraker.Anycubic));
        Assert.Null(Moonraker.FilamentId("", Moonraker.Anycubic));
        Assert.Equal("OFIE3vOf", Moonraker.FilamentId("pla  matte", Moonraker.Anycubic));
        Assert.Equal("OFmjN2bc", Moonraker.FilamentId("Anycubic PLA", Moonraker.Anycubic));
    }

    [Theory]
    [InlineData("printing", "printing")]
    [InlineData("preheating", "printing")]
    [InlineData("paused", "paused")]
    [InlineData("pausing", "paused")]
    [InlineData("idle", "standby")]
    [InlineData(null, "standby")]
    [InlineData("done", "complete")]
    [InlineData("failed", "error")]
    [InlineData("stopped", "cancelled")]
    public void Maps_the_printer_state_to_print_stats(string? state, string expected) =>
        Assert.Equal(expected, Moonraker.PrintState(state));

    [Theory]
    [InlineData("SDCARD_PRINT_FILE FILENAME=\"Benchy PLA.gcode\"", "Benchy PLA.gcode")]
    [InlineData("SDCARD_PRINT_FILE FILENAME=cube.gcode", "cube.gcode")]
    [InlineData("sdcard_print_file filename=\"it's.gcode\"", "it's.gcode")]
    [InlineData("PAUSE", null)]
    [InlineData("SDCARD_PRINT_FILE", null)]
    [InlineData("G28\nSDCARD_PRINT_FILE FILENAME=x.gcode", null)]
    public void Reads_only_the_print_start_command(string script, string? expected) =>
        Assert.Equal(expected, Moonraker.PrintFileName(script));

    [Theory]
    [InlineData("/server/info")]
    [InlineData("/server/database/item")]
    [InlineData("/server/files/upload")]
    [InlineData("/printer/objects/query")]
    [InlineData("/printer/gcode/script")]
    public void Moonraker_paths_take_the_slicer_key(string path) =>
        Assert.Equal(ApiAuth.Kind.Slicer, ApiAuth.Classify(new PathString(path)));
}
