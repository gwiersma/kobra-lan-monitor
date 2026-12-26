using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class AceDryingTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    // One polled report; the printer sends the same kind whether drying started in the app or on its screen.
    private static int? Left(PrinterState state, string dryingStatus)
    {
        using var report = JsonDocument.Parse(
            $$$"""{"action":"getInfo","data":{"multi_color_box":[{"id":0,"drying_status":{{{dryingStatus}}}}]}}""");
        state.ApplyMessage("multiColorBox", report.RootElement);
        return Assert.Single(state.AceBoxes).DryingRemainingMinutes;
    }

    [Fact]
    public void Counts_down_a_cycle_that_started_on_the_printer_without_a_remaining_time()
    {
        var clock = new ManualClock();
        var state = new PrinterState { Clock = clock };
        const string on = """{"status":1,"target_temp":45,"duration":360}""";
        Assert.Null(Left(state, """{"status":0,"target_temp":0,"duration":0}"""));
        Assert.Equal(360, Left(state, on));
        clock.Now += TimeSpan.FromMinutes(90.5);
        Assert.Equal(270, Left(state, on));
        clock.Now += TimeSpan.FromHours(9);
        Assert.Equal(0, Left(state, on));

        // The next cycle starts from the top again.
        Assert.Null(Left(state, """{"status":0,"target_temp":0,"duration":0}"""));
        Assert.Equal(360, Left(state, on));
    }

    [Fact]
    public void The_printers_own_remaining_time_wins_and_keeps_counting_between_changes()
    {
        var clock = new ManualClock();
        var state = new PrinterState { Clock = clock };
        Assert.Equal(200, Left(state, """{"status":1,"duration":360,"remain_time":200}"""));
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(195, Left(state, """{"status":1,"duration":360,"remain_time":200}"""));
        Assert.Equal(190, Left(state, """{"status":1,"duration":360,"remain_time":190}"""));
    }

    [Fact]
    public void Does_not_guess_the_time_left_of_a_cycle_it_did_not_see_start() =>
        Assert.Null(Left(new PrinterState(), """{"status":1,"target_temp":45,"duration":360}"""));

    [Fact]
    public void Reports_dryer_settings_and_clears_them_when_the_printer_changes()
    {
        using var report = JsonDocument.Parse("""
            {"data":{"multi_color_box":[{"drying_status":{"status":1,"target_temp":47,"duration":390}}]}}
            """);
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report.RootElement);

        var snapshot = state.Snapshot();
        Assert.True(snapshot.DryingOn);
        Assert.Equal(47, snapshot.DryingTargetTemp);
        Assert.Equal(390, snapshot.DryingDurationMinutes);

        state.Reset();
        snapshot = state.Snapshot();
        Assert.Null(snapshot.DryingOn);
        Assert.Null(snapshot.DryingTargetTemp);
        Assert.Null(snapshot.DryingDurationMinutes);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"duration":null}""")]
    public void Accepts_reports_without_a_drying_duration(string dryingStatus)
    {
        using var status = JsonDocument.Parse(dryingStatus);
        var report = JsonSerializer.SerializeToElement(new
        {
            action = "getInfo",
            data = new { multi_color_box = new[] { new { id = 0, drying_status = status.RootElement } } },
        });
        var state = new PrinterState();
        state.ApplyMessage("multiColorBox", report);

        Assert.Null(state.Snapshot().DryingDurationMinutes);
    }

    [Fact]
    public void Tracks_detected_boxes_by_id_and_keeps_other_units_after_a_dryer_report()
    {
        var state = new PrinterState();
        using var inventory = JsonDocument.Parse("""
            {"action":"getInfo","data":{"multi_color_box":[
              {"id":5,"model_id":40001,"temp":27,"loaded_slot":2,"slots":[{"index":2,"type":"PETG","color":[1,2,3]}],
               "drying_status":{"status":0,"target_temp":0,"duration":0}},
              {"id":-1,"temp":0},
              {"id":2,"model_id":40002,"temp":45,"loaded_slot":0,"slots":[{"index":0,"type":"PLA","color":[200,50,5]}],
               "drying_status":{"status":1,"target_temp":50,"duration":480}}
            ]}}
            """);
        state.ApplyMessage("multiColorBox", inventory.RootElement);

        using var start = JsonDocument.Parse("""
            {"action":"setDry","data":{"multi_color_box":[
              {"id":5,"drying_status":{"status":1,"target_temp":45,"duration":360}}
            ]}}
            """);
        state.ApplyMessage("multiColorBox", start.RootElement);
        Assert.Collection(state.Snapshot().AceBoxes,
            first =>
            {
                Assert.Equal(2, first.Id);
                Assert.Equal(480, first.DryingDurationMinutes);
                Assert.Equal(0, first.LoadedSlot);
                Assert.Equal(65, first.MaxDryingTemp);
            },
            second =>
            {
                Assert.Equal(5, second.Id);
                Assert.Equal(360, second.DryingDurationMinutes);
                Assert.Equal(45, second.DryingTargetTemp);
                Assert.Equal("PETG", Assert.Single(second.Slots!).Type);
                Assert.Equal(40001, second.ModelId);
                Assert.Equal(55, second.MaxDryingTemp);
            });
        Assert.Equal(2, state.ResolveAceBoxId(null));
        Assert.Equal(5, state.ResolveAceBoxId(5));
        Assert.Null(state.ResolveAceBoxId(0));
        Assert.Null(state.ResolveAceBoxId(-1));

        using var single = JsonDocument.Parse("""{"action":"getInfo","data":{"multi_color_box":[{"id":5}]}}""");
        state.ApplyMessage("multiColorBox", single.RootElement);
        Assert.Equal(5, Assert.Single(state.Snapshot().AceBoxes).Id);
        Assert.Null(state.ResolveAceBoxId(2));

        using var empty = JsonDocument.Parse("""{"action":"getInfo","data":{"multi_color_box":[]}}""");
        state.ApplyMessage("multiColorBox", empty.RootElement);
        Assert.Empty(state.Snapshot().AceBoxes);
        Assert.Null(state.ResolveAceBoxId(5));
    }

    [Theory]
    [InlineData(40001, 55, false)]
    [InlineData(40002, 65, true)]
    [InlineData(null, 55, false)]
    [InlineData(40999, 55, false)]
    public void The_limit_follows_the_model_and_not_the_box_position(int? modelId, int maxTemp, bool accepts65)
    {
        var state = new PrinterState();
        var report = JsonSerializer.SerializeToElement(new
        {
            action = "getInfo",
            data = new { multi_color_box = new[] { new { id = 0, model_id = modelId } } },
        });
        state.ApplyMessage("multiColorBox", report);
        using var update = JsonDocument.Parse("""
            {"action":"setDry","data":{"multi_color_box":[{"id":0,"drying_status":{"status":0}}]}}
            """);
        state.ApplyMessage("multiColorBox", update.RootElement);

        var box = Assert.Single(state.AceBoxes);
        Assert.Equal(maxTemp, box.MaxDryingTemp);
        Assert.Equal(accepts65, DryingPresets.IsValidCycle(65, 480, box.MaxDryingTemp));
        Assert.False(DryingPresets.IsValidCycle(66, 480, box.MaxDryingTemp));
    }

    // Reported by an S1 Max that unloads slot 2 (live 26/12/2026).
    [Fact]
    public void Unloading_keeps_its_slot_when_the_printer_stops_naming_it()
    {
        var state = new PrinterState();
        foreach (var slot in new[] { 1, -1 })
        {
            using var report = JsonDocument.Parse($$$"""
                {"type":"multiColorBox","action":"getInfo","data":{"multi_color_box":[{"id":0,"loaded_slot":1,"feed_status":{"code":200,"type":2,"current_status":1,"slot_index":{{{slot}}}}}]}}
                """);
            state.ApplyMessage("multiColorBox", report.RootElement);
        }
        Assert.Equal((1, "heating"), (state.Feed?.Slot, state.Feed?.Step));
    }
}
