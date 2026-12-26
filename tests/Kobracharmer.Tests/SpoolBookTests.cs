using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public sealed class SpoolBookTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("spools").FullName;
    private readonly SpoolBook _book;

    public SpoolBookTests() => _book = new SpoolBook(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static FilamentSlot Tagged(int? percent, string type = "PETG", string colour = "#0000FF") => new(1, type, colour, 5, percent) { EditStatus = 0 };
    private static FilamentSlot ByHand(string type = "PETG", string colour = "#0000FF") => new(1, type, colour, 5) { EditStatus = 1 };

    private FilamentSlot Seen(FilamentSlot slot, SpoolBook? book = null) =>
        (book ?? _book).Apply("p", [new AceBox(0, null, null, [slot], null, null, null, null)])[0].Slots![0];

    [Fact]
    public void A_spool_is_one_kilo_until_told_otherwise()
    {
        Assert.Equal(400, Seen(Tagged(40)).RemainingGrams);
        _book.Set("p", 0, Tagged(40), 250, null);
        Assert.Equal(100, Seen(Tagged(40)).RemainingGrams);
        Assert.Equal(75, Seen(Tagged(30)).RemainingGrams);
        Assert.Equal(75, Seen(Tagged(30), new SpoolBook(_directory)).RemainingGrams);   // survives a restart
    }

    [Fact]
    public void Another_spool_goes_back_to_one_kilo()
    {
        FilamentSlot[] others = [new(1, "", "#000000", 0) { EditStatus = 2 }, Tagged(100), Tagged(40, "PLA"), Tagged(40, colour: "#FF0000")];
        foreach (var other in others)
        {
            _book.Set("p", 0, Tagged(40), 250, null);
            Seen(other);
            Assert.Equal(1000, Seen(Tagged(40)).SpoolGrams);
        }
        _book.Set("p", 0, ByHand(), 250, 100);
        Assert.Null(Seen(Tagged(null)).RemainingGrams);
    }

    [Fact]
    public void A_correction_by_hand_or_a_rounding_step_keeps_the_weight()
    {
        _book.Set("p", 0, ByHand(), 500, 200);
        Assert.Equal(200, Seen(ByHand("PLA", "#FF0000")).RemainingGrams);
        _book.Set("p", 0, Tagged(40), 500, null);
        Assert.Equal(500, Seen(Tagged(42)).SpoolGrams);
    }

    [Fact]
    public void Prints_are_taken_off_an_amount_entered_by_hand()
    {
        _book.Set("p", 0, ByHand(), 1000, 300);
        var print = new ActivePrint { GramsPerFilament = [80, 5], MaxProgress = 50, Slots = [new(0, 0, 1), new(1, 0, 3)] };
        _book.Use("p", print.UsedPerSlot(ok: true));
        Assert.Equal(220, Seen(ByHand()).RemainingGrams);
        _book.Use("p", print.UsedPerSlot(ok: false));
        Assert.Equal(180, Seen(ByHand()).RemainingGrams);
        _book.Use("p", [(0, 1, 500)]);
        Assert.Equal(0, Seen(ByHand()).RemainingGrams);
    }

    private static readonly FilamentSlot Gone = new(0, "", "#000000", 0) { EditStatus = 2 };

    private FilamentSlot[] SeenAll(params FilamentSlot[] slots) => SeenAll(_book, slots);
    private static FilamentSlot[] SeenAll(SpoolBook book, params FilamentSlot[] slots) =>
        [.. book.Apply("p", [new AceBox(0, null, null, [.. slots.Select((slot, i) => slot with { Index = i })], null, null, null, null)])[0].Slots!];

    [Fact]
    public void What_the_printer_reported_is_kept_when_it_forgets()   // #186
    {
        Seen(Tagged(88));
        Assert.Equal(880, Seen(Tagged(null)).RemainingGrams);
        Assert.Equal(880, Seen(Tagged(null), new SpoolBook(_directory)).RemainingGrams);
        _book.Use("p", [(0, 1, 100)]);
        Assert.Equal(780, Seen(Tagged(null)).RemainingGrams);
        var again = Seen(Tagged(77));   // the printer knows it again
        Assert.Equal((770, null), (again.RemainingGrams, again.LeftGrams));
        Assert.Null(Seen(Tagged(null, "PLA")).RemainingGrams);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_ace_restart_keeps_the_spools(bool appRestartsToo)   // #186
    {
        var book = _book;
        SeenAll(Tagged(88), ByHand(), ByHand("PLA"));
        book.Set("p", 0, ByHand() with { Index = 1 }, 500, 200);
        if (appRestartsToo) book = new SpoolBook(_directory);
        Assert.All(SeenAll(book, Gone, Gone, Gone), slot => Assert.Null(slot.RemainingGrams));
        SeenAll(book, Tagged(null), Gone, Gone);   // the spools come back one by one
        var back = SeenAll(book, Tagged(null), ByHand(), ByHand("PLA"));
        Assert.Equal([880, 200, null], back.Select(slot => slot.RemainingGrams));
        Assert.Equal(500, back[1].SpoolGrams);
    }

    [Fact]
    public void A_spool_swapped_while_the_ace_was_off_or_taken_out_is_forgotten()
    {
        SeenAll(Tagged(88), ByHand(), Tagged(60));
        _book.Set("p", 0, ByHand() with { Index = 1 }, 500, 200);
        SeenAll(Gone, Gone, Gone);
        Assert.Equal([null, null, 600], SeenAll(Tagged(null, "PLA"), ByHand(colour: "#FF0000"), Tagged(null)).Select(slot => slot.RemainingGrams));
        SeenAll(Tagged(null, "PLA"), ByHand(colour: "#FF0000"), Gone);   // one spool: taken out by someone
        Assert.Null(SeenAll(Tagged(null, "PLA"), ByHand(colour: "#FF0000"), Tagged(null))[2].RemainingGrams);
    }

    [Theory]
    [InlineData(null, null, 250, 100.0, true)]
    [InlineData("PETG", "#0B359A", null, null, true)]
    [InlineData(null, null, 0, null, false)]
    [InlineData(null, null, 2000, null, false)]
    [InlineData(null, null, 250, 300.0, false)]
    [InlineData(null, null, null, -1.0, false)]
    [InlineData(" ", null, null, null, false)]
    [InlineData(null, "blue", null, null, false)]
    public void Requests_are_checked(string? type, string? colour, int? full, double? left, bool ok) =>
        Assert.Equal(ok, SpoolEndpoints.Validate(new(0, 1, type, colour, full, left)) == null);
}
