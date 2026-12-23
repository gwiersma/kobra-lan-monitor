using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class AceRemainingTests
{
    private static readonly GcodeMetadata Print = new()
    {
        FilamentTypes = ["PLA", "PETG"],
        FilamentColours = ["#FF0000", "#FFFFFF"],
        FilamentMmPerFilament = [40000, 5000],
        FilamentGramsPerFilament = [120, 15],
    };

    [Fact]
    public void Reads_remaining_filament_from_consumables_percent_or_a_percentage_weight()
    {
        using var report = JsonDocument.Parse("""
            {"action":"getInfo","data":{"multi_color_box":[{"id":0,"slots":[
              {"index":0,"type":"PLA","color":[255,0,0],"status":5,"consumables_percent":8,"weight":900},
              {"index":1,"type":"PETG","color":[255,255,255],"status":5,"weight":60},
              {"index":2,"type":"PLA","color":[0,0,0],"status":5,"weight":750},
              {"index":3,"type":"PLA","color":[0,0,0],"status":5}
            ]}]}}
            """);
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);

        var slots = state.AceBoxes.Single().Slots!;
        Assert.Equal([8, 60, null, null], slots.Select(slot => slot.RemainingPercent));
        Assert.Equal([80, 600, null, null], slots.Select(slot => slot.RemainingGrams));
    }

    [Fact]
    public void Warns_when_a_slot_has_less_left_than_the_print_needs()
    {
        AceBox[] boxes = [new(0, null, null, [new(0, "PLA", "#FF0000", 5, 8), new(1, "PETG", "#FFFFFF", 5, 60)], null, null, null, null)];

        var warnings = AceMapping.Warnings(Print, null, boxes);

        // 8% of a 1 kg spool is ~80 g, less than the 120 g filament 1 needs; 60% (~600 g) covers 15 g.
        Assert.Equal(["ACE 1 slot 1 has about 8% left (~80 g on a 1 kg spool); this print needs 120 g."], warnings);
        var (settings, error) = AceMapping.ForPrintStart(Print, null, boxes);
        Assert.Null(error);   // a warning, not a refusal: the spool size is a guess
        Assert.NotNull(settings);
    }

    [Fact]
    public void No_warning_without_a_reported_remainder_or_for_unmapped_single_colour_prints()
    {
        AceBox[] boxes = [new(0, null, null, [new(0, "PLA", "#FF0000", 5), new(1, "PETG", "#FFFFFF", 5)], null, null, null, null)];
        Assert.Empty(AceMapping.Warnings(Print, null, boxes));

        var single = new GcodeMetadata { FilamentTypes = ["PLA"], FilamentGramsPerFilament = [500] };
        AceBox[] low = [new(0, null, null, [new(0, "PLA", "#FF0000", 5, 1)], null, null, null, null)];
        Assert.Empty(AceMapping.Warnings(single, null, low));
        Assert.Single(AceMapping.Warnings(single, [new SlotAssignment(0, 0, 0)], low));
    }

    [Fact]
    public void Spools_without_rfid_have_no_known_remaining_amount()
    {
        // Captured on a Kobra S1 Max with ACE Pro (#83): no RFID spools, so an empty sku and
        // consumables_percent 0 on every slot.
        using var report = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "ace-pro-s1max-no-rfid.json")));
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);

        var slots = state.AceBoxes.Single().Slots!;
        Assert.Equal(["PETG", "ASA", "PETG", "PLA+"], slots.Select(s => s.Type));
        Assert.Equal(["#FFFFFF", "#212721", "#010101", "#212721"], slots.Select(s => s.ColorHex));
        Assert.All(slots, s => Assert.Null(s.RemainingPercent));
        Assert.Empty(AceMapping.Warnings(Print, null, state.AceBoxes));
        Assert.Equal(27, state.AceBoxes.Single().Temperature);
        Assert.Equal(21, state.AceBoxes.Single().Humidity);
    }

    [Fact]
    public void Rfid_spools_report_a_percentage_even_with_an_empty_sku()
    {
        // Live capture from a Kobra S1 Max with ACE 2 Pro: every "sku" is empty, slot 4 reports 88%.
        using var report = JsonDocument.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Fixtures", "ace-pro-s1max-rfid-88.json")));
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);

        var slots = state.AceBoxes.Single().Slots!;
        Assert.Equal([null, null, null, 88], slots.Select(s => s.RemainingPercent));
    }
}
