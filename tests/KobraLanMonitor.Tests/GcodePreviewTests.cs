using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class GcodePreviewTests
{
    // A 10 mm square, two layers, after a purge line far away at X200 that must not be drawn.
    private const string Square = """
        G90
        M83
        G1 X200 Y0 Z0.2 F3000
        G1 X250 Y0 E5
        ;LAYER_CHANGE
        ;Z:0.2
        G1 X0 Y0 F3000
        G1 X10 Y0 E0.5
        G1 X10 Y10 E0.5
        G1 X0 Y10 E0.5
        G1 X0 Y0 E0.5
        ;LAYER_CHANGE
        ;Z:0.4
        G1 Z0.4
        G1 X10 Y0 E0.5 ; comment
        G1 X10 Y10 E0.5
        G0 X5 Y5
        G1 X5 Y5 E-0.8
        """;

    [Fact]
    public void Renders_a_png_that_fills_the_image_with_the_model_only()
    {
        var png = GcodePreview.Render(Write(Square), ["#FF0000"])!;
        var (width, height, pixels) = Decode(png);
        Assert.Equal((GcodePreview.Size, GcodePreview.Size), (width, height));

        int minX = width, maxX = 0, minY = height, maxY = 0, drawn = 0;
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var i = (y * width + x) * 4;
            if (pixels[i + 3] == 0) continue;
            drawn++;
            Assert.True(pixels[i] > pixels[i + 1] && pixels[i] > pixels[i + 2], "drawn in the filament colour");
            (minX, maxX, minY, maxY) = (Math.Min(minX, x), Math.Max(maxX, x), Math.Min(minY, y), Math.Max(maxY, y));
        }
        Assert.True(drawn > 500, $"only {drawn} pixels drawn");
        // Scaled to the square alone: a drawn purge line at X200–250 would shrink it to a few pixels.
        Assert.True(maxX - minX > GcodePreview.Size / 2, $"model spans {maxX - minX} px");
    }

    [Fact]
    public void Renders_each_tools_colour_even_when_an_intervening_colour_is_missing()
    {
        var path = Write("""
            G90
            M83
            T0
            G1 X20 E1
            G1 Y10
            T2 ; blue
            G1 X0 E1
            ; filament_colour = #FF0000;;#0000FF
            """);
        var (metadata, _) = GcodeMetadataReader.Read(path);
        Assert.Equal(["#FF0000", "", "#0000FF"], metadata.FilamentColours);
        var (_, _, pixels) = Decode(GcodePreview.Render(path, metadata.FilamentColours)!);
        Assert.Contains(pixels.Chunk(4), p => p[3] == 255 && p[0] > 0 && p[2] == 0);
        Assert.Contains(pixels.Chunk(4), p => p[3] == 255 && p[0] == 0 && p[2] > 0);
    }

    [Fact]
    public void No_extrusion_gives_no_preview()
    {
        Assert.Null(GcodePreview.Render(Write("G28\nG1 X10 Y10 F3000\nM104 S0\n")));
    }

    [Fact]
    public void Draws_relative_moves_and_absolute_extrusion_without_layer_markers()
    {
        Assert.NotNull(GcodePreview.Render(Write("G91\nG1 Z0.2\nM82\nG92 E0\nG1 X20 E1\nG1 Y20 E2\nG1 X-20 E3\n")));
    }

    [Fact]
    public void Reads_filament_use_per_filament()
    {
        var (metadata, _) = GcodeMetadataReader.Read(Write("G28\n; filament used [mm] = 1037.42, 20.5\n; filament used [g] = 3.09, 0.06\n; total filament used [g] = 3.15\n"));
        Assert.Equal([1037.42, 20.5], metadata.FilamentMmPerFilament);
        Assert.Equal([3.09, 0.06], metadata.FilamentGramsPerFilament);
        Assert.Equal(3.15, metadata.FilamentGrams);
    }

    private static string Write(string gcode)
    {
        var path = Path.Combine(Path.GetTempPath(), $"kobra-preview-{Guid.NewGuid():N}.gcode");
        File.WriteAllText(path, gcode.ReplaceLineEndings("\n"));
        return path;
    }

    // Enough of a PNG decoder for what EncodePng writes: RGBA8, filter type 0 on every row.
    private static (int Width, int Height, byte[] Pixels) Decode(byte[] png)
    {
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);
        int width = 0, height = 0, offset = 8;
        using var data = new MemoryStream();
        while (offset < png.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(offset));
            var type = Encoding.ASCII.GetString(png, offset + 4, 4);
            var body = png.AsSpan(offset + 8, length);
            if (type == "IHDR") (width, height) = (BinaryPrimitives.ReadInt32BigEndian(body), BinaryPrimitives.ReadInt32BigEndian(body[4..]));
            if (type == "IDAT") data.Write(body);
            offset += 12 + length;
        }
        data.Position = 0;
        using var zlib = new ZLibStream(data, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var bytes = raw.ToArray();
        Assert.Equal(height * (width * 4 + 1), bytes.Length);
        var pixels = new byte[width * height * 4];
        for (var row = 0; row < height; row++)
        {
            Assert.Equal(0, bytes[row * (width * 4 + 1)]);
            Array.Copy(bytes, row * (width * 4 + 1) + 1, pixels, row * width * 4, width * 4);
        }
        return (width, height, pixels);
    }
}
