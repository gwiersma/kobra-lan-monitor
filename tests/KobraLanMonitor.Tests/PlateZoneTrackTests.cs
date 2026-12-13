using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class PlateZoneTrackTests
{
    private const int W = PlateComparison.DetailWidth, H = PlateComparison.DetailHeight;

    private static byte[] Fixture() =>
        File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "plate-s1max-empty-detail.gray"));

    // The plate moved down by dy pixels and grown by zoom around the centre (as the real plate
    // does between heights): a point p of the original is at (p - c) * (1 + zoom) + c + (0, dy).
    private static byte[] Moved(byte[] frame, double zoom, double dy)
    {
        var result = new byte[frame.Length];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var sx = Math.Clamp((x - W / 2.0) / (1 + zoom) + W / 2.0, 0, W - 1.001);
                var sy = Math.Clamp((y - dy - H / 2.0) / (1 + zoom) + H / 2.0, 0, H - 1.001);
                int x0 = (int)sx, y0 = (int)sy;
                double fx = sx - x0, fy = sy - y0;
                result[y * W + x] = (byte)Math.Round(frame[y0 * W + x0] * (1 - fx) * (1 - fy) + frame[y0 * W + x0 + 1] * fx * (1 - fy)
                    + frame[(y0 + 1) * W + x0] * (1 - fx) * fy + frame[(y0 + 1) * W + x0 + 1] * fx * fy);
            }
        return result;
    }

    private static PlateZonePoint Expected(PlateZonePoint p, double zoom, double dy) =>
        new(((p.X * W - W / 2.0) * (1 + zoom) + W / 2.0) / W, ((p.Y * H - H / 2.0) * (1 + zoom) + H / 2.0 + dy) / H);

    // The textured part of the real fixture (the window is blacked out).
    private static readonly PlateZonePoint[] Zone = [new(0.25, 0.42), new(0.70, 0.40), new(0.66, 0.66), new(0.28, 0.68)];

    [Fact]
    public void The_zone_follows_the_plate_through_the_heights()
    {
        // 1.5 px down and 0.3% larger per mm, 40 mm: 60 px and 12% in all, far beyond one match.
        var empty = Fixture();
        var heights = Enumerable.Range(0, 41).Select(i => 10.0 + i).ToList();
        var frames = heights.ToDictionary(z => z, z => Moved(empty, (z - 10) * 0.003, (z - 10) * 1.5));

        var track = PlateZoneFollower.Follow(Zone, 10.0, heights, z => frames[z], W, H);

        Assert.Empty(track.Lost);
        Assert.Equal(41, track.Heights.Count);
        foreach (var z in heights)
        {
            var followed = track.Heights[(int)Math.Round(z * 10)];
            var expected = Zone.Select(p => Expected(p, (z - 10) * 0.003, (z - 10) * 1.5)).ToArray();
            Assert.Equal(4, followed.Length);
            for (var i = 0; i < 4; i++)
            {
                Assert.InRange(Math.Abs(followed[i].X - expected[i].X) * W, 0, 2.0);
                Assert.InRange(Math.Abs(followed[i].Y - expected[i].Y) * H, 0, 2.0);
            }
        }
    }

    [Fact]
    public void The_zone_is_followed_both_ways_from_where_it_was_drawn()
    {
        var empty = Fixture();
        var heights = Enumerable.Range(0, 21).Select(i => 50.0 + i).ToList();
        var frames = heights.ToDictionary(z => z, z => Moved(empty, (z - 60) * 0.003, (z - 60) * 1.5));
        var drawn = Zone.Select(p => Expected(p, 0, 0)).ToArray();

        var track = PlateZoneFollower.Follow(drawn, 60.0, heights, z => frames[z], W, H);

        Assert.Empty(track.Lost);
        Assert.Equal(drawn, track.Heights[600]);
        var low = track.Heights[500][0];
        var expected = Expected(Zone[0], -0.03, -15);
        Assert.InRange(Math.Abs(low.Y - expected.Y) * H, 0, 2.0);
    }

    [Fact]
    public void A_height_without_a_match_keeps_the_zone_of_the_height_before()
    {
        var empty = Fixture();
        var heights = new List<double> { 10, 11, 12 };
        var frames = new Dictionary<double, byte[]?> { [10] = empty, [11] = new byte[W * H], [12] = Moved(empty, 0, 1.5) };

        var track = PlateZoneFollower.Follow(Zone, 10, heights, z => frames[z], W, H);

        Assert.Equal([110], track.Lost);
        Assert.Equal(track.Heights[100], track.Heights[110]);
        Assert.InRange(Math.Abs(track.Heights[120][0].Y - Expected(Zone[0], 0, 1.5).Y) * H, 0, 1.0);
    }

    [Fact]
    public void A_zone_partly_out_of_the_picture_is_clipped_to_it()
    {
        PlateZonePoint[] zone = [new(0.2, 0.5), new(0.8, 0.5), new(0.8, 1.3), new(0.2, 1.3)];
        // The same outline; clipping may start it at another corner.
        Assert.Equal(new HashSet<PlateZonePoint> { new(0.2, 0.5), new(0.8, 0.5), new(0.8, 1), new(0.2, 1) },
            PlateZone.Clip(zone).ToHashSet());
        Assert.Equal(4, PlateZone.Clip(zone).Length);
        Assert.Empty(PlateZone.Clip([new(0.2, 1.1), new(0.8, 1.1), new(0.5, 1.5)]));
        // A corner cut off adds two: up to MaxPoints + ClipPoints, which the comparison accepts.
        var clipped = PlateZone.Clip([new(-0.2, 0.5), new(0.5, -0.2), new(1.2, 0.5), new(0.5, 1.2)]);
        Assert.Equal(8, clipped.Length);
        Assert.True(PlateZone.IsValid(clipped, PlateZone.MaxPoints + PlateZone.ClipPoints));
    }

    [Fact]
    public void A_track_only_counts_for_the_zone_it_was_made_from()
    {
        var heights = new Dictionary<int, PlateZonePoint[]> { [100] = Zone, [120] = [new(0.1, 0.1), new(0.5, 0.1), new(0.3, 0.5)] };
        var track = new PlateZoneTrack(10.0, Zone, heights, []);
        var settings = new PlateCheckSettings(Zone: Zone, ZoneZ: 10.0);

        Assert.True(track.Matches(settings));
        Assert.False(track.Matches(settings with { ZoneZ = 12.0 }));
        Assert.False(track.Matches(settings with { ZoneZ = null }));
        Assert.False(track.Matches(settings with { Zone = [.. Zone.Skip(1)] }));
        Assert.Equal(heights[120], track.At(11.6));
        Assert.Equal(heights[100], track.At(3));
    }
}
