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

    private static AceBox Box(int? loaded, bool? autoFeed, params FilamentSlot[] slots) =>
        new(0, null, loaded, [.. slots], null, null, null, null, AutoFeed: autoFeed);

    [Fact]
    public void A_single_colour_print_is_short_when_the_loaded_spool_holds_too_little()
    {
        var print = new GcodeMetadata { FilamentTypes = ["PETG"], FilamentGramsPerFilament = [240] };
        FilamentSlot low = new(0, "PETG", "#0000FF", 5, 17), full = new(1, "PETG", "#0000FF", 5, 90);

        Assert.Equal("ACE 1 slot 1 has about 170 g left, this print needs 240 g.", AceMapping.Shortage(print, null, [Box(0, false, low, full)]));
        Assert.Null(AceMapping.Shortage(print, null, [Box(1, false, low, full)]));
        Assert.Null(AceMapping.Shortage(print, [new(0, 0, 1)], [Box(0, false, low, full)]));   // the chosen slot counts
        Assert.Null(AceMapping.Shortage(print, null, [Box(0, true, low, full)]));              // run-out refill takes over
        Assert.NotNull(AceMapping.Shortage(print, null, [Box(0, true, low, full with { ColorHex = "#FF0000" })]));
    }

    [Fact]
    public void Unknown_amounts_are_never_short()
    {
        var print = new GcodeMetadata { FilamentTypes = ["PETG"], FilamentGrams = 240 };
        Assert.Null(AceMapping.Shortage(print, null, [Box(0, false, new FilamentSlot(0, "PETG", "#0000FF", 5))]));
        Assert.Null(AceMapping.Shortage(print, null, [Box(-1, false, new FilamentSlot(0, "PETG", "#0000FF", 5, 1))]));
        Assert.Null(AceMapping.Shortage(null, null, [Box(0, false, new FilamentSlot(0, "PETG", "#0000FF", 5, 1))]));
        Assert.NotNull(AceMapping.Shortage(print, null, [Box(0, false, new FilamentSlot(0, "PETG", "#0000FF", 5, 1))]));
    }

    [Fact]
    public void Filaments_from_the_same_slot_are_added_up() =>
        Assert.Contains("needs 135 g", AceMapping.Shortage(Print, [new(0, 0, 0), new(1, 0, 0)], [Box(0, false, new FilamentSlot(0, "PLA", "#FF0000", 5, 13))]));
}
