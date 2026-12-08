using System.Text.Json;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class PrintStatisticsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly FilamentPrices NoPrices = new();

    private static readonly GcodeMetadata TwoColours = new()
    {
        FilamentTypes = ["PLA", "PETG-CF"],
        FilamentGramsPerFilament = [100, 50],
    };

    private static StatisticsObservation Printer(string state, int? progress = null, int? elapsed = null, string file = "part.gcode") =>
        new(true, state, file, progress, elapsed);

    [Fact]
    public void A_finished_print_counts_once_with_its_time_and_filament()
    {
        var stats = new PrinterStatistics();
        Assert.True(PrintStatisticsRules.Observe(stats, Printer("printing", 10, 60), TwoColours, NoPrices, T0));
        PrintStatisticsRules.Observe(stats, Printer("printing", 100, 3600), null, NoPrices, T0.AddHours(1));
        Assert.True(PrintStatisticsRules.Observe(stats, Printer("finished", 100, 3600), null, NoPrices, T0.AddHours(1)));
        // The printer keeps showing "finished" until the next print: no second count.
        Assert.False(PrintStatisticsRules.Observe(stats, Printer("finished"), null, NoPrices, T0.AddHours(2)));

        Assert.Equal(1, stats.Prints);
        Assert.Equal(0, stats.PrintsFailed);
        Assert.Equal(3600, stats.PrintSeconds);
        Assert.Equal(150, stats.FilamentGrams);
        Assert.Equal(150, stats.NozzleGrams);
        Assert.Equal(50, stats.NozzleAbrasiveGrams);
        Assert.Null(stats.Current);
    }

    [Fact]
    public void A_cancelled_print_counts_as_failed_with_its_progress_share()
    {
        var stats = new PrinterStatistics();
        PrintStatisticsRules.Observe(stats, Printer("printing", 40, 1200), TwoColours, NoPrices, T0);
        PrintStatisticsRules.Observe(stats, Printer("stoped", 40, 1200), null, NoPrices, T0.AddMinutes(20));

        Assert.Equal(1, stats.Prints);
        Assert.Equal(1, stats.PrintsFailed);
        Assert.Equal(60, stats.FilamentGrams, 6);
        Assert.Equal(20, stats.NozzleAbrasiveGrams, 6);
    }

    [Fact]
    public void A_restart_mid_print_neither_loses_nor_doubles_it()
    {
        var dir = Directory.CreateTempSubdirectory("kobra-stats-").FullName;
        try
        {
            var store = new PrintStatisticsStore(dir);
            var stats = new PrinterStatistics();
            PrintStatisticsRules.Observe(stats, Printer("printing", 30, 600), TwoColours, NoPrices, T0);
            store.Save(new Dictionary<string, PrinterStatistics> { ["p1"] = stats });

            // After the restart the printer is still printing, then finishes.
            var reloaded = store.Load()["p1"];
            Assert.False(PrintStatisticsRules.Observe(reloaded, Printer("printing", 30, 600), null, NoPrices, T0.AddMinutes(5)));
            PrintStatisticsRules.Observe(reloaded, Printer("finished", 100, 1800), null, NoPrices, T0.AddMinutes(30));

            Assert.Equal(1, reloaded.Prints);
            Assert.Equal(150, reloaded.FilamentGrams);
            Assert.Equal(1800, reloaded.PrintSeconds);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Prints_from_outside_the_queue_count_without_filament_data()
    {
        var stats = new PrinterStatistics();
        PrintStatisticsRules.Observe(stats, Printer("printing", 5, 0), null, NoPrices, T0);
        PrintStatisticsRules.Observe(stats, Printer("finished", 100, 0), null, NoPrices, T0.AddMinutes(45));

        Assert.Equal(1, stats.Prints);
        Assert.Equal(1, stats.PrintsWithoutFilamentData);
        Assert.Equal(0, stats.FilamentGrams);
        // No elapsed counter from the printer: the time the app saw it running.
        Assert.Equal(45 * 60, stats.PrintSeconds);
    }

    [Fact]
    public void A_missed_end_counts_as_failed()
    {
        var stats = new PrinterStatistics();
        PrintStatisticsRules.Observe(stats, Printer("printing", 50, 600), null, NoPrices, T0);
        // Disconnected and unknown states change nothing.
        Assert.False(PrintStatisticsRules.Observe(stats, new StatisticsObservation(false, null, null, null, null), null, NoPrices, T0));
        Assert.False(PrintStatisticsRules.Observe(stats, Printer("something_new"), null, NoPrices, T0));
        PrintStatisticsRules.Observe(stats, Printer("free"), null, NoPrices, T0.AddHours(1));
        Assert.Equal(1, stats.PrintsFailed);

        // A new file while one was tracked: the first one ended unseen.
        PrintStatisticsRules.Observe(stats, Printer("printing", 10, 60, "a.gcode"), null, NoPrices, T0);
        PrintStatisticsRules.Observe(stats, Printer("printing", 10, 60, "b.gcode"), null, NoPrices, T0);
        Assert.Equal((2, 2), (stats.Prints, stats.PrintsFailed));
        Assert.Equal("b.gcode", stats.Current?.FileName);
    }

    [Fact]
    public void Cost_uses_the_price_per_type_or_the_default()
    {
        var prices = new FilamentPrices { DefaultPerKg = 20, PerKg = new() { ["petg-cf"] = 60 } };
        var stats = new PrinterStatistics();
        PrintStatisticsRules.Observe(stats, Printer("printing", 1, 1), TwoColours, prices, T0);
        PrintStatisticsRules.Observe(stats, Printer("finished", 100, 10), null, prices, T0);
        // 100 g PLA at 20/kg + 50 g PETG-CF at 60/kg.
        Assert.Equal(2 + 3, stats.FilamentCost, 6);

        var none = new PrinterStatistics();
        PrintStatisticsRules.Observe(none, Printer("printing", 1, 1), TwoColours, NoPrices, T0);
        PrintStatisticsRules.Observe(none, Printer("finished", 100, 10), null, NoPrices, T0);
        Assert.Equal(0, none.FilamentCost);
    }

    [Fact]
    public void Replacing_the_nozzle_resets_only_the_nozzle_counters()
    {
        var stats = new PrinterStatistics { Prints = 3, FilamentGrams = 900, NozzleGrams = 900, NozzleAbrasiveGrams = 200 };
        PrintStatisticsRules.NozzleReplaced(stats, T0);
        Assert.Equal((3, 900.0, 0.0, 0.0, T0), (stats.Prints, stats.FilamentGrams, stats.NozzleGrams, stats.NozzleAbrasiveGrams, stats.NozzleReplacedAt));
    }

    [Theory]
    [InlineData("PLA-CF", true)]
    [InlineData("PAHT-CF", true)]
    [InlineData("PA6-CF", true)]
    [InlineData("PC-GF", true)]
    [InlineData("PETG CF", true)]
    [InlineData("PLA", false)]
    [InlineData("PLA+", false)]
    [InlineData("PETG", false)]
    [InlineData("TPU 95A", false)]
    [InlineData(null, false)]
    public void Abrasive_types_are_carbon_or_glass_filled(string? type, bool abrasive) =>
        Assert.Equal(abrasive, PrintStatisticsRules.IsAbrasive(type));

    [Fact]
    public void Prices_read_back_from_settings_still_match_any_case()
    {
        var json = JsonSerializer.Serialize(new FilamentPrices { PerKg = new() { ["PLA"] = 25 } });
        var prices = JsonSerializer.Deserialize<FilamentPrices>(json)!;
        Assert.Equal(25, prices.PriceFor("pla"));
        Assert.Null(prices.PriceFor("PETG"));
    }
}
