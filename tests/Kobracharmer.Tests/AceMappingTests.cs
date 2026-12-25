using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class AceMappingTests
{
    // Two ACE units: box 0 has red PLA, empty, white PETG, unknown; box 1 has a black PLA in slot 2.
    private static readonly AceBox[] Boxes =
    [
        new(0, null, null, [new(0, "PLA", "#FF0000", 5), new(1, "", "#888888", 0), new(2, "PETG", "#FFFFFF", 5), new(3, "PLA", "#00FF00", 1)], null, null, null, null),
        new(1, null, null, [new(1, "PLA", "#000000", 5)], null, null, null, null),
    ];

    private static GcodeMetadata TwoColours(params double[] mm) => new()
    {
        FilamentTypes = ["PLA", "PLA", "PETG"],
        FilamentColours = ["#101010", "#F00000", "#EEEEEE"],
        FilamentMmPerFilament = mm.Length > 0 ? mm : [100, 50, 0],
        FilamentGramsPerFilament = [3, 1.5, 0],
    };

    [Fact]
    public void Only_filaments_with_usage_count()
    {
        Assert.Equal([0, 1], AceMapping.UsedFilaments(TwoColours()));
        Assert.True(AceMapping.IsMultiColour(TwoColours()));
        Assert.False(AceMapping.IsMultiColour(TwoColours(100, 0, 0)));
        Assert.Equal([0], AceMapping.UsedFilaments(new GcodeMetadata { FilamentColours = ["#FFFFFF"] }));
    }

    [Fact]
    public void Suggests_ready_slots_of_the_same_material_with_the_nearest_colour()
    {
        Assert.Equal([new SlotAssignment(0, 1, 1), new SlotAssignment(1, 0, 0)], AceMapping.Suggest(TwoColours(), Boxes));
    }

    [Fact]
    public void Print_start_sends_the_documented_ams_settings()
    {
        var (settings, error) = AceMapping.ForPrintStart(TwoColours(), null, Boxes);
        Assert.Null(error);
        Assert.Equal(
            """{"use_ams":true,"ams_box_mapping":[{"paint_index":0,"ams_index":5,"paint_color":[16,16,16,255],"ams_color":[0,0,0,255],"material_type":"PLA"},{"paint_index":1,"ams_index":0,"paint_color":[240,0,0,255],"ams_color":[255,0,0,255],"material_type":"PLA"}]}""",
            JsonSerializer.Serialize(settings));
    }

    [Fact]
    public void Single_colour_without_a_mapping_sends_nothing_but_a_saved_mapping_is_sent()
    {
        var single = TwoColours(100, 0, 0);
        Assert.Equal((null, null), AceMapping.ForPrintStart(single, null, Boxes));
        var (settings, error) = AceMapping.ForPrintStart(single, [new SlotAssignment(0, 0, 2)], Boxes);
        Assert.Null(error);
        Assert.Contains("\"ams_index\":2", JsonSerializer.Serialize(settings));
    }

    [Theory]
    [InlineData(0, 1, "is empty")]
    [InlineData(0, 3, "is empty")]
    [InlineData(2, 0, "isn't reported")]
    public void Refuses_to_start_with_an_empty_or_missing_slot(int box, int slot, string message)
    {
        var (settings, error) = AceMapping.ForPrintStart(TwoColours(), [new(0, box, slot), new(1, 0, 0)], Boxes);
        Assert.Null(settings);
        Assert.Contains(message, error);
    }

    [Fact]
    public void Refuses_multi_colour_without_slots_or_with_a_filament_left_out()
    {
        Assert.Contains("needs ACE slots", AceMapping.ForPrintStart(TwoColours(), null, []).Error);
        Assert.Contains("Filament 2", AceMapping.ForPrintStart(TwoColours(), [new(0, 0, 0)], Boxes).Error);
    }

    [Fact]
    public void Describes_material_mismatch_and_validates_choices()
    {
        var described = AceMapping.Describe(TwoColours(), [new(0, 0, 2), new(1, 0, 0)], Boxes);
        Assert.Equal("The G-code expects PLA, the slot holds PETG.", described[0].Warning);
        Assert.Null(described[1].Warning);
        Assert.Equal(1.5, described[1].Grams);

        Assert.Null(AceMapping.Validate(TwoColours(), [new(0, 1, 1)], Boxes));
        Assert.Contains("doesn't use filament 3", AceMapping.Validate(TwoColours(), [new(2, 0, 0)], Boxes));
        Assert.Contains("one slot", AceMapping.Validate(TwoColours(), [new(0, 0, 0), new(0, 1, 1)], Boxes));
        Assert.Contains("isn't reported", AceMapping.Validate(TwoColours(), [new(0, 1, 0)], Boxes));
    }

    [Fact]
    public void Print_start_message_carries_the_mapping_only_when_there_is_one()
    {
        var id = Guid.Parse("02fd3987-a2ff-244e-7c95-7fe257a9ef70");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1660201929871);
        Assert.Equal(
            """{"type":"print","action":"start","timestamp":1660201929871,"msgid":"02fd3987-a2ff-244e-7c95-7fe257a9ef70","data":{"taskid":"-1","filename":"a.gcode","filepath":"/","filetype":1}}""",
            MqttMonitorService.PrintStartPayload("a.gcode", "/", null, at, id));
        var (settings, _) = AceMapping.ForPrintStart(TwoColours(), null, Boxes);
        using var message = JsonDocument.Parse(MqttMonitorService.PrintStartPayload("a.gcode", "/", settings, at, id));
        var ams = message.RootElement.GetProperty("data").GetProperty("ams_settings");
        Assert.True(ams.GetProperty("use_ams").GetBoolean());
        Assert.Equal(2, ams.GetProperty("ams_box_mapping").GetArrayLength());
    }

    [Theory]
    [InlineData("PLA", "PLA+", true)]
    [InlineData("PLA Silk", "PLA-CF", true)]
    [InlineData("PLA", "PETG", false)]
    [InlineData(null, "ABS", true)]
    public void Material_families(string? a, string b, bool same) => Assert.Equal(same, AceMapping.SameFamily(a, b));

    [Fact]
    public void A_stored_file_without_known_gcode_takes_one_slot()
    {
        AceBox[] boxes = [new(0, null, null, [new(0, "PLA", "#FF0000", 5), new(1, "PETG", "#00FF00", 5)], null, null, null, null)];
        Assert.Equal((null, null), AceMapping.ForStoredFile(null, null, boxes));
        var (settings, error) = AceMapping.ForStoredFile(null, [new(0, 0, 1)], boxes);
        Assert.Null(error);
        Assert.Contains("\"ams_index\":1", System.Text.Json.JsonSerializer.Serialize(settings));
        Assert.NotNull(AceMapping.ForStoredFile(null, [new(0, 0, 1), new(1, 0, 0)], boxes).Error);
        Assert.NotNull(AceMapping.ForStoredFile(null, [new(0, 0, 3)], boxes).Error);
    }
}
