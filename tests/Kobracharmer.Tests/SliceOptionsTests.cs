using System.Text.Json;
using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class SliceOptionsTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    // autoArrange: a preset from before #179, when it could still be turned off.
    public void Browser_json_maps_to_sidecar_settings()
    {
        var options = JsonSerializer.Deserialize<SliceOptions>(
            """{"layerHeight":0.28,"wallLoops":3,"infillDensity":20,"infillPattern":"gyroid","supports":true,"supportType":"tree(auto)","brimType":"no_brim","autoArrange":false,"autoOrient":true}""",
            Web)!;
        Assert.Null(options.Validate());
        var json = JsonSerializer.Serialize(options.ToSidecar());
        Assert.Equal(
            """{"settings":{"layer_height":0.28,"wall_loops":3,"sparse_infill_density":20,"sparse_infill_pattern":"gyroid","enable_support":true,"support_type":"tree(auto)","brim_type":"no_brim"},"arrange":true,"orient":true}""",
            json);
    }

    [Fact]
    public void Empty_options_change_nothing()
    {
        Assert.True(new SliceOptions().IsEmpty);
        Assert.False(new SliceOptions().ChangesSettings);
        Assert.False(new SliceOptions(AutoOrient: true).ChangesSettings);
        Assert.True(new SliceOptions(WallLoops: 3).ChangesSettings);
        Assert.Equal("""{"settings":{},"arrange":true,"orient":false}""", JsonSerializer.Serialize(new SliceOptions().ToSidecar()));
    }

    [Theory]
    [InlineData("""{"layerHeight":0.01}""", "Layer height")]
    [InlineData("""{"layerHeight":2}""", "Layer height")]
    [InlineData("""{"wallLoops":21}""", "Walls")]
    [InlineData("""{"topShellLayers":-1}""", "Top and bottom")]
    [InlineData("""{"infillDensity":101}""", "Infill density")]
    [InlineData("""{"infillPattern":"zig-zag"}""", "infill pattern")]
    [InlineData("""{"supportType":"organic"}""", "support type")]
    [InlineData("""{"brimType":"huge"}""", "brim type")]
    [InlineData("""{"brimWidth":51}""", "Brim width")]
    public void Out_of_range_values_are_refused(string json, string error) =>
        Assert.Contains(error, JsonSerializer.Deserialize<SliceOptions>(json, Web)!.Validate());

    [Fact]
    public void Patterns_match_the_sidecar_list()
    {
        // docker/slicer/server.py keeps the same allowlist; both were checked against OrcaSlicer 2.5.3.
        var server = File.ReadAllText(Path.Combine(FindRoot(), "docker", "slicer", "server.py"));
        foreach (var value in SliceOptions.InfillPatterns.Concat(SliceOptions.SupportTypes).Concat(SliceOptions.BrimTypes))
            Assert.Contains($"\"{value}\"", server);
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "Kobracharmer.csproj")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }
}
