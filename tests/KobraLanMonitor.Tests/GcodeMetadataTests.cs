using System.Text;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class GcodeMetadataTests
{
    // Real output: Anycubic Slicer Next 2.0.0.5 CLI, 20 mm cube, "Anycubic Kobra 3 Max 0.4 nozzle" /
    // "0.20mm Standard" / "Anycubic PLA". Only the moves in the middle were cut out.
    private static readonly string Fixture =
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "anycubic-slicer-next-2.0.0.5-kobra3max.gcode");

    // A 1x1 PNG.
    private const string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static (GcodeMetadata, GcodeThumbnail?) ReadText(string text) =>
        GcodeMetadataReader.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void Reads_real_orcaslicer_output_from_the_slicer_sidecar()
    {
        // Real output of the sidecar: OrcaSlicer 2.5.3 CLI, 20 mm cube, "Anycubic Kobra S1 Max 0.4 nozzle" /
        // "0.20mm Standard" / "Anycubic PETG", 20% infill. Only the layers after the first were cut out.
        var (meta, thumb) = GcodeMetadataReader.Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", "orcaslicer-2.5.3-kobras1max.gcode"));

        Assert.Equal("OrcaSlicer 2.5.3", meta.GeneratedBy);
        Assert.Equal("Anycubic Kobra S1 Max", meta.PrinterModel);
        Assert.Equal(100, meta.LayerCount);
        Assert.Equal(21 * 60 + 8, meta.EstimatedSeconds);
        Assert.Equal(1336.44, meta.FilamentMm);
        Assert.Equal(4.08, meta.FilamentGrams);
        Assert.Equal(["PETG"], meta.FilamentTypes);
        Assert.Equal(["#F2754E"], meta.FilamentColours);
        Assert.Null(thumb); // no OpenGL on the command line: the app renders one (#56)
    }

    [Fact]
    public void Reads_real_anycubic_slicer_next_output()
    {
        var (meta, thumb) = GcodeMetadataReader.Read(Fixture);

        Assert.Equal("AnycubicSlicerNext 2.0.0.5", meta.GeneratedBy);
        Assert.Equal("Anycubic Kobra 3 Max", meta.PrinterModel);
        Assert.Equal(100, meta.LayerCount);
        Assert.Equal(16 * 60 + 23, meta.EstimatedSeconds);
        Assert.Equal(31 * 60 + 31, meta.EstimatedSilentSeconds);
        Assert.Equal(13 * 60 + 6, meta.EstimatedSportSeconds);
        Assert.Equal(1037.42, meta.FilamentMm);
        Assert.Equal(3.09, meta.FilamentGrams);
        Assert.Equal(["PLA"], meta.FilamentTypes);
        Assert.Equal(["#F2754E"], meta.FilamentColours);
        // The headless CLI writes no thumbnail (it needs OpenGL); GUI exports do.
        Assert.Null(thumb);
        Assert.Null(meta.ThumbnailContentType);
    }

    [Fact]
    public void Picks_the_largest_browser_viewable_thumbnail()
    {
        // Block format as written by src/libslic3r/GCode/Thumbnails.hpp (AnycubicSlicerNext).
        var gcode = File.ReadAllText(Fixture).Replace("; HEADER_BLOCK_END\n", $"""
            ; HEADER_BLOCK_END

            ; THUMBNAIL_BLOCK_START

            ;
            ; thumbnail_QOI begin 512x512 8
            ; cW9pZgAA
            ; thumbnail_QOI end
            ; THUMBNAIL_BLOCK_END

            ; THUMBNAIL_BLOCK_START

            ;
            ; thumbnail begin 230x110 {TinyPngBase64.Length}
            ; {TinyPngBase64[..60]}
            ; {TinyPngBase64[60..]}
            ; thumbnail end
            ; THUMBNAIL_BLOCK_END

            ; THUMBNAIL_BLOCK_START

            ;
            ; thumbnail begin 32x32 {TinyPngBase64.Length}
            ; {TinyPngBase64}
            ; thumbnail end
            ; THUMBNAIL_BLOCK_END

            """.Replace("\r\n", "\n"));

        var (meta, thumb) = ReadText(gcode);

        Assert.NotNull(thumb);
        Assert.Equal("image/png", thumb!.ContentType);
        Assert.Equal(Convert.FromBase64String(TinyPngBase64), thumb.Data); // the 230x110 one, not QOI
        Assert.Equal("image/png", meta.ThumbnailContentType);
        Assert.Equal(16 * 60 + 23, meta.EstimatedSeconds); // footer still read
    }

    [Fact]
    public void Reads_footer_of_a_file_much_larger_than_the_read_windows()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kobra-big-{Guid.NewGuid():N}.gcode");
        try
        {
            var text = File.ReadAllText(Fixture);
            var split = text.IndexOf("; EXECUTABLE_BLOCK_END", StringComparison.Ordinal);
            using (var w = new StreamWriter(path))
            {
                w.Write(text[..split]);
                var move = "G1 X100.123 Y100.456 E0.01234\n";
                for (var written = 0L; written < GcodeMetadataReader.HeadBytes + 3L * GcodeMetadataReader.TailBytes; written += move.Length)
                    w.Write(move);
                w.Write(text[split..]);
            }

            var (meta, _) = GcodeMetadataReader.Read(path);

            Assert.Equal("AnycubicSlicerNext 2.0.0.5", meta.GeneratedBy);
            Assert.Equal(3.09, meta.FilamentGrams);
            Assert.Equal(16 * 60 + 23, meta.EstimatedSeconds);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Multi_material_values_are_summed_and_listed()
    {
        var (meta, _) = ReadText("""
            ; generated by OrcaSlicer 2.5.3 on 2026-12-01 at 10:00:00
            G28
            ; filament used [mm] = 1000.50, 250.25
            ; filament used [g] = 3.00, 0.75
            ; total filament used [g] = 3.75
            ; estimated printing time (normal mode) = 1d 2h 3m 4s
            ; filament_type = PLA;PETG
            ; filament_colour = #FFFFFF;#000000
            """);

        Assert.Equal("OrcaSlicer 2.5.3", meta.GeneratedBy);
        Assert.Equal(1250.75, meta.FilamentMm);
        Assert.Equal(3.75, meta.FilamentGrams);
        Assert.Equal(86400 + 2 * 3600 + 3 * 60 + 4, meta.EstimatedSeconds);
        Assert.Equal(["PLA", "PETG"], meta.FilamentTypes);
        Assert.Equal(["#FFFFFF", "#000000"], meta.FilamentColours);
    }

    [Theory]
    [InlineData("")]
    [InlineData("G28\nG1 X10\n")]
    [InlineData("; thumbnail begin 10x10 5\n; !!!not-base64!!!\n; thumbnail end\n; estimated printing time (normal mode) = soon\n")]
    public void Missing_or_broken_metadata_gives_empty_values_not_errors(string text)
    {
        var (meta, thumb) = ReadText(text);

        Assert.Null(thumb);
        Assert.Null(meta.EstimatedSeconds);
        Assert.Null(meta.FilamentGrams);
        Assert.Empty(meta.FilamentTypes);
    }

    [Theory]
    [InlineData("16m 23s", 983)]
    [InlineData("45s", 45)]
    [InlineData("2h 0m 5s", 7205)]
    [InlineData("1d 1h", 90000)]
    [InlineData("", null)]
    public void Parses_durations(string text, int? seconds) =>
        Assert.Equal(seconds, GcodeMetadataReader.ParseDuration(text));
}
