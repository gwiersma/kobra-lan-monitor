using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class SliceSelectionTests
{
    private const string K3M04 = "Anycubic Kobra 3 Max 0.4 nozzle";
    private const string K3M06 = "Anycubic Kobra 3 Max 0.6 nozzle";
    private const string Standard04 = "0.20mm Standard @Anycubic Kobra 3 Max 0.4 nozzle";
    private const string Standard06 = "0.30mm Standard @Anycubic Kobra 3 Max 0.6 nozzle";
    private const string Pla04 = "Anycubic PLA @Anycubic Kobra 3 Max 0.4 nozzle";
    private const string Kobra3Pla = "Anycubic PLA @Anycubic Kobra 3 0.4 nozzle";

    private static readonly SlicerCatalog Catalog = new("1.3.2611.15",
        [new(K3M04, "Anycubic Kobra 3 Max", "0.4"), new(K3M06, "Anycubic Kobra 3 Max", "0.6")],
        [new(Standard04, [K3M04], LayerHeight: "0.2"), new(Standard06, [K3M06], LayerHeight: "0.3")],
        [new(Pla04, [K3M04], Type: "PLA", Vendor: "Anycubic"), new(Kobra3Pla, ["Anycubic Kobra 3 0.4 nozzle"], Type: "PLA")]);

    [Fact]
    public void A_selection_of_compatible_catalog_profiles_is_valid() =>
        Assert.Null(Catalog.Validate(new([K3M04, K3M06], [Standard04, Standard06], [Pla04])));

    [Theory]
    [InlineData(new string[0], new[] { Standard04 }, new[] { Pla04 }, "at least one printer profile")]
    [InlineData(new[] { K3M04 }, new string[0], new[] { Pla04 }, "at least one process")]
    [InlineData(new[] { K3M04 }, new[] { Standard04 }, new string[0], "at least one filament")]
    [InlineData(new[] { "Nope" }, new[] { Standard04 }, new[] { Pla04 }, "Unknown printer profile: Nope")]
    [InlineData(new[] { K3M04 }, new[] { "Nope" }, new[] { Pla04 }, "Unknown process profile: Nope")]
    [InlineData(new[] { K3M04 }, new[] { Standard06 }, new[] { Pla04 }, "doesn't suit")]
    [InlineData(new[] { K3M04 }, new[] { Standard04 }, new[] { Kobra3Pla }, "doesn't suit")]
    public void Invalid_selections_are_refused(string[] machines, string[] processes, string[] filaments, string error) =>
        Assert.Contains(error, Catalog.Validate(new(machines, processes, filaments)));

    [Fact]
    public void Normalizing_drops_duplicates_and_a_last_choice_that_is_no_longer_enabled()
    {
        var last = new SliceChoice(K3M06, Standard06, Pla04);
        var kept = SlicerCatalog.Normalize(new([K3M04, K3M04, K3M06], [Standard06], [Pla04]), last);
        Assert.Equal([K3M04, K3M06], kept.Machines);
        Assert.Equal(last, kept.Last);

        var dropped = SlicerCatalog.Normalize(new([K3M04], [Standard04], [Pla04]), last);
        Assert.Null(dropped.Last);
    }

    [Fact]
    public void A_choice_is_enabled_only_when_all_three_profiles_are_selected()
    {
        var selection = new SliceProfileSelection([K3M04], [Standard04], [Pla04]);
        Assert.True(SlicerCatalog.IsEnabled(selection, new(K3M04, Standard04, Pla04)));
        Assert.False(SlicerCatalog.IsEnabled(selection, new(K3M04, Standard04, Kobra3Pla)));
        Assert.False(SlicerCatalog.IsEnabled(selection, new(K3M06, Standard04, Pla04)));
    }
}
