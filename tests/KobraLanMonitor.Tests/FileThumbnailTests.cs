using System.Text.Json;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class FileThumbnailTests
{
    [Fact]
    public void A_file_without_a_thumbnail_has_no_image()
    {
        // Captured on a Kobra S1 Max (#89) for a G-code sent from Slicer Next.
        using var details = JsonDocument.Parse("""{"thumbnail":"","svg_image":"","png_image":""}""");
        Assert.Null(PrinterControlEndpoints.FileThumbnail(details.RootElement));
    }

    [Fact]
    public void Prefers_the_png_and_falls_back_to_the_thumbnail_field()
    {
        using var both = JsonDocument.Parse("""{"thumbnail":"b2xk","png_image":"cG5n"}""");
        Assert.Equal("cG5n", PrinterControlEndpoints.FileThumbnail(both.RootElement));
        using var old = JsonDocument.Parse("""{"thumbnail":"b2xk","png_image":""}""");
        Assert.Equal("b2xk", PrinterControlEndpoints.FileThumbnail(old.RootElement));
    }
}
