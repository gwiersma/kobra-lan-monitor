using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public sealed class ClimateHistoryTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private readonly string _directory = Directory.CreateTempSubdirectory("climate").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static AceBox[] Ace(int? humidity, bool drying = false) => [new(0, 27, null, [], drying, null, null, null, humidity)];

    [Fact]
    public void Stores_a_reading_per_five_minutes_and_when_drying_changes()
    {
        var history = new ClimateHistory(_directory);
        Assert.True(history.Record("p", Ace(40), T0));
        Assert.False(history.Record("p", Ace(41), T0.AddMinutes(1)));
        Assert.True(history.Record("p", Ace(41, drying: true), T0.AddMinutes(2)));
        Assert.True(history.Record("p", Ace(30, drying: true), T0.AddMinutes(7)));

        // A new instance reads the same file: a restart keeps the history.
        var unit = Assert.Single(new ClimateHistory(_directory).Since("p", T0));
        Assert.Equal([40, 41, 30], unit.Samples.Select(sample => sample.Humidity));
        Assert.Equal([false, true, true], unit.Samples.Select(sample => sample.Drying));
        Assert.Single(history.Since("p", T0.AddMinutes(5))[0].Samples);
        Assert.Empty(history.Since("other", T0));
    }

    [Fact]
    public void Drops_readings_older_than_a_week_and_skips_empty_ones()
    {
        var history = new ClimateHistory(_directory);
        history.Record("p", Ace(40), T0);
        history.Record("p", Ace(35), T0.AddDays(8));
        Assert.Equal(35, Assert.Single(history.Since("p", T0)[0].Samples).Humidity);
        Assert.False(history.Record("q", [new AceBox(0, null, null, [], null, null, null, null)], T0));
    }
}
