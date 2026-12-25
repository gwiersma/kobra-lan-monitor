using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class GcodeObjectsTests
{
    private static T With<T>(string gcode, Func<string, T> read)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, gcode);
            return read(path);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("anycubic-slicer-next-2.0.0.5-kobra3max.gcode", "cube.stl_id_0_copy_0", "cube")]
    [InlineData("orcaslicer-2.5.3-kobras1max.gcode", "model.stl_id_0_copy_0", "model")]
    public void Reads_the_objects_of_real_gcode(string file, string name, string label)
    {
        var item = Assert.Single(GcodeObjects.Read(Path.Combine(AppContext.BaseDirectory, "Fixtures", file)));
        Assert.Equal(name, item.Name);
        Assert.Equal(label, item.Label);
        Assert.True(item.Outline.Count >= 4);
    }

    [Theory]
    [InlineData("floorplaat.stl-Dowel-Connector-1_id_2_copy_0", "floorplaat-Dowel-Connector-1")]
    [InlineData("temperature_tower.drc_id_0_copy_0", "temperature tower")]
    [InlineData("odd", "odd")]
    public void Labels_are_readable(string name, string label) => Assert.Equal(label, new GcodeObject(name, []).Label);

    [Fact]
    public void Broken_definitions_and_everything_after_the_first_layer_are_left_out() =>
        Assert.Equal(["a"], With("""
            EXCLUDE_OBJECT_DEFINE NAME=a CENTER=1,1 POLYGON=[[0,0],[2,0],[2,2]]
            EXCLUDE_OBJECT_DEFINE NAME=a CENTER=1,1 POLYGON=[[0,0],[2,0],[2,2]]
            EXCLUDE_OBJECT_DEFINE NAME=b POLYGON=[[0,0],[x,0],[2,2]]
            EXCLUDE_OBJECT_DEFINE NAME=c
            EXCLUDE_OBJECT_DEFINE
            ;LAYER_CHANGE
            EXCLUDE_OBJECT_DEFINE NAME=late POLYGON=[[0,0],[2,0],[2,2]]
            """, GcodeObjects.Read).Select(item => item.Name));

    [Theory]
    [InlineData(0, 0.0)]
    [InlineData(-3, -3.0)]
    [InlineData(40, 40.0)]
    public void Knows_how_close_the_print_is_to_the_edge(float x, double distance) =>
        Assert.Equal(distance, GcodeObjects.EdgeDistance([new("a", [[x, 100], [200, 100], [200, 200]])], new PrintBed(0, 350, 0, 350)));

    [Fact]
    public void Without_a_bed_or_objects_the_distance_is_unknown()
    {
        Assert.Null(GcodeObjects.EdgeDistance([new("a", [[0, 0]])], null));
        Assert.Null(GcodeObjects.EdgeDistance([], new PrintBed(0, 350, 0, 350)));
    }
}
