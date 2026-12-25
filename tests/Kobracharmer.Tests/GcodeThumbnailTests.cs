using System.Text;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class GcodeThumbnailTests : IDisposable
{
    // The real Slicer Next fixture is trimmed to one extrusion move; add a printed square so there
    // is something to draw.
    private readonly string Fixture = Path.GetTempFileName();

    public GcodeThumbnailTests()
    {
        var source = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "anycubic-slicer-next-2.0.0.5-kobra3max.gcode"));
        var moves = new StringBuilder(";TYPE:Outer wall\n");
        for (var layer = 1; layer <= 10; layer++)
            moves.Append($"G1 Z{layer * 0.2:0.0}\nG1 X200 Y200 E1\nG1 X220 Y200 E1\nG1 X220 Y220 E1\nG1 X200 Y220 E1\nG1 X200 Y200 E1\n");
        var marker = source.IndexOf(";LAYER_CHANGE\n", StringComparison.Ordinal) + ";LAYER_CHANGE\n".Length;
        File.WriteAllText(Fixture, source.Insert(marker, moves.ToString()));
    }

    public void Dispose() => File.Delete(Fixture);

    [Fact]
    public void Adds_a_thumbnail_after_the_header_and_leaves_the_rest_byte_for_byte()
    {
        var original = File.ReadAllBytes(Fixture);
        var (metadata, embedded) = GcodeMetadataReader.Read(Fixture);
        Assert.Null(embedded);

        var (content, length) = GcodeThumbnails.OpenForUpload(Fixture, metadata);
        byte[] uploaded;
        using (content)
        using (var copy = new MemoryStream())
        {
            content.CopyTo(copy);
            uploaded = copy.ToArray();
        }

        Assert.Equal(length, uploaded.LongLength);
        var text = Encoding.UTF8.GetString(uploaded);
        var start = text.IndexOf("; THUMBNAIL_BLOCK_START\n", StringComparison.Ordinal);
        var end = text.IndexOf("; THUMBNAIL_BLOCK_END\n\n", StringComparison.Ordinal) + "; THUMBNAIL_BLOCK_END\n\n".Length;
        Assert.True(start > text.IndexOf("; HEADER_BLOCK_END\n", StringComparison.Ordinal));
        Assert.True(start < text.IndexOf("; EXECUTABLE_BLOCK_START", StringComparison.Ordinal));
        // Removing the block gives back the stored file exactly.
        Assert.Equal(original, uploaded[..start].Concat(uploaded[end..]).ToArray());
        Assert.Contains("; thumbnail begin 230x110 ", text);
        Assert.All(text[start..end].Split('\n').Where(line => line.Length > 0), line => Assert.True(line.Length <= 80, line));

        // The app's own reader finds it, at the size the slicer asked for.
        var temporary = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(temporary, uploaded);
            var (_, thumbnail) = GcodeMetadataReader.Read(temporary);
            Assert.NotNull(thumbnail);
            Assert.Equal("image/png", thumbnail.ContentType);
            Assert.Equal(230, ReadInt(thumbnail.Data, 16));
            Assert.Equal(110, ReadInt(thumbnail.Data, 20));
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    [Fact]
    public void G_code_with_a_thumbnail_is_passed_through()
    {
        var (metadata, _) = GcodeMetadataReader.Read(Fixture);
        var (content, length) = GcodeThumbnails.OpenForUpload(Fixture, metadata with { ThumbnailContentType = "image/png" });
        using (content) Assert.IsType<FileStream>(content);
        Assert.Equal(new FileInfo(Fixture).Length, length);
    }

    [Theory]
    [InlineData("; thumbnails = 230x110/PNG\n", "230x110")]
    [InlineData("; thumbnails = 96x96/PNG, 300x300/JPG, 400x300\n; thumbnails_format = PNG\n", "96x96 400x300")]
    [InlineData("; thumbnails = 300x300\n; thumbnails_format = QOI\n", "")]
    [InlineData("G1 X1\n", "230x110")]
    public void Reads_the_requested_png_sizes(string tail, string expected)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(tail));
        var sizes = GcodeThumbnails.RequestedSizes(stream).Select(size => $"{size.Width}x{size.Height}");
        Assert.Equal(expected, string.Join(' ', sizes));
    }

    private static int ReadInt(byte[] png, int offset) =>
        png[offset] << 24 | png[offset + 1] << 16 | png[offset + 2] << 8 | png[offset + 3];
}
