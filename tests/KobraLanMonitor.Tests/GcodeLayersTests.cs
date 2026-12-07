using System.Buffers.Binary;
using System.Text;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class GcodeLayersTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("kobra-layers-test-");

    public void Dispose() => _directory.Delete(recursive: true);

    private (LayerIndex Index, string Layers) Build(string gcode)
    {
        var path = Path.Combine(_directory.FullName, "job.gcode");
        File.WriteAllText(path, gcode);
        var layers = Path.Combine(_directory.FullName, "job.layers");
        return (GcodeLayers.Build(path, layers), layers);
    }

    private static float[] Moves(LayerIndex index, string layers, int number)
    {
        var bytes = File.ReadAllBytes(layers).AsSpan((int)index.Layers[number].Offset, index.Layers[number].Segments * 16);
        var floats = new float[bytes.Length / 4];
        for (var i = 0; i < floats.Length; i++) floats[i] = BinaryPrimitives.ReadSingleLittleEndian(bytes[(i * 4)..]);
        return floats;
    }

    [Fact]
    public void Splits_at_layer_markers_skips_purge_lines_and_simplifies_straight_paths()
    {
        var gcode = new StringBuilder("G90\nM83\nG1 X0 Y-5 Z0.2\nG1 X100 Y-5 E5 ; purge line before the first layer\n");
        gcode.Append(";LAYER_CHANGE\nG1 Z0.2\nG1 X0 Y0\n");
        for (var i = 1; i <= 100; i++) gcode.Append($"G1 X{i * 0.2:0.0} Y0 E0.01\n");          // 100 tiny collinear moves
        gcode.Append("G1 X20 Y20 E1\nG1 X20 Y0 E1\n");                                          // a corner, then back down
        gcode.Append(";LAYER_CHANGE\nG1 Z0.4\nG1 X0 Y0\nG1 X10 Y0 E1\nG0 X50 Y50\nG1 X60 Y50 E1\n"); // a travel splits the path

        var (index, layers) = Build(gcode.ToString());

        Assert.Equal(2, index.Layers.Count);
        Assert.Equal(0.2f, index.Layers[0].Z, 3);
        Assert.Equal(0.4f, index.Layers[1].Z, 3);
        Assert.Equal([0, 0, 20, 0, 20, 0, 20, 20, 20, 20, 20, 0], Moves(index, layers, 0));
        Assert.Equal([0, 0, 10, 0, 50, 50, 60, 50], Moves(index, layers, 1));
        Assert.Equal(new LayerBounds(0, 60, 0, 50, 0.2f, 0.4f), index.Bounds with { MinZ = 0.2f, MaxZ = 0.4f });
        Assert.Equal(0f, index.Bounds.MinY);   // the purge line at Y-5 isn't in the bounds
    }

    [Fact]
    public void Without_markers_a_new_height_starts_a_layer()
    {
        var (index, _) = Build("G90\nM82\nG92 E0\nG1 Z0.3\nG1 X0 Y0\nG1 X5 Y0 E1\nG1 Z0.6\nG1 X0 Y0 E2\nG1 Z0.9\nG1 X0 Y5 E3\n");
        Assert.Equal([0.3f, 0.6f, 0.9f], index.Layers.Select(layer => layer.Z));
    }

    [Fact]
    public async Task Copies_the_requested_layers_with_their_numbers_within_the_size_limit()
    {
        var gcode = new StringBuilder("G90\nM83\n");
        for (var layer = 0; layer < 5; layer++)
            gcode.Append($";LAYER_CHANGE\nG1 Z{(layer + 1) * 0.2:0.0}\nG1 X0 Y0\nG1 X10 Y0 E1\nG1 X10 Y10 E1\n");
        var (index, layers) = Build(gcode.ToString());

        using var all = new MemoryStream();
        Assert.Equal(3, await GcodeLayers.CopyLayersAsync(layers, index, [4, 0, 9, 2], all, 1 << 20, CancellationToken.None));
        var bytes = all.ToArray();
        Assert.Equal(3 * (8 + 2 * 16), bytes.Length);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));

        using var limited = new MemoryStream();
        Assert.Equal(1, await GcodeLayers.CopyLayersAsync(layers, index, [0, 1, 2], limited, 50, CancellationToken.None));
    }

    [Fact]
    public void Index_round_trips_and_older_formats_are_rebuilt()
    {
        var (index, layers) = Build("G90\nM83\n;LAYER_CHANGE\nG1 Z0.2\nG1 X0 Y0\nG1 X10 Y0 E1\n");
        var indexPath = Path.Combine(_directory.FullName, "job.layers.json");
        GcodeLayers.WriteIndex(indexPath, index);
        var read = GcodeLayers.ReadIndex(indexPath, layers);
        Assert.NotNull(read);
        Assert.Equal(index.Layers, read.Layers);
        GcodeLayers.WriteIndex(indexPath, index with { Version = 0 });
        Assert.Null(GcodeLayers.ReadIndex(indexPath, layers));
    }
}
