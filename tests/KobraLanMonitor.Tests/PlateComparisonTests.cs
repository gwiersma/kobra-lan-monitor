using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class PlateComparisonTests
{
    private const int W = PlateComparison.Width, H = PlateComparison.Height;

    // An empty plate: a textured surface (PEI-like gradient with a grid), as the camera sees it.
    private static byte[] EmptyPlate(double brightness = 1.0, int seed = 1)
    {
        var random = new Random(seed);
        var frame = new byte[W * H];
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var value = 90 + x / 4 + y / 6 + ((x % 20 == 0 || y % 20 == 0) ? 25 : 0) + random.Next(-4, 5);
                frame[y * W + x] = (byte)Math.Clamp(value * brightness, 0, 255);
            }
        return frame;
    }

    private static byte[] WithObject(byte[] plate, int x0, int y0, int width, int height, byte shade = 230)
    {
        var frame = (byte[])plate.Clone();
        for (var y = y0; y < y0 + height; y++)
            for (var x = x0; x < x0 + width; x++)
                frame[y * W + x] = shade;
        return frame;
    }

    private static readonly PlateCheckSettings Defaults = new();

    [Fact]
    public void The_same_empty_plate_is_empty()
    {
        var result = PlateComparison.Compare(EmptyPlate(seed: 1), EmptyPlate(seed: 2), Defaults);
        Assert.Equal(PlateVerdict.Empty, result.Verdict);
        Assert.True(result.ChangedPercent < 0.5, $"{result.ChangedPercent}%");
    }

    [Fact]
    public void A_darker_or_brighter_frame_of_an_empty_plate_is_still_empty()
    {
        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(EmptyPlate(), EmptyPlate(0.8, 3), Defaults).Verdict);
        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(EmptyPlate(), EmptyPlate(1.15, 4), Defaults).Verdict);
    }

    [Fact]
    public void A_print_on_the_plate_is_seen()
    {
        var reference = EmptyPlate();
        // A 20 x 20 mm part is roughly 8 x 8 pixels at this size on a 500 mm bed.
        var small = PlateComparison.Compare(reference, WithObject(EmptyPlate(seed: 5), 70, 70, 8, 8), Defaults);
        Assert.Equal(PlateVerdict.ObjectSeen, small.Verdict);
        var dark = PlateComparison.Compare(reference, WithObject(EmptyPlate(seed: 6), 40, 50, 30, 20, shade: 20), Defaults);
        Assert.Equal(PlateVerdict.ObjectSeen, dark.Verdict);
    }

    [Theory]
    [InlineData(2, 230, 1.0)]
    [InlineData(3, 60, 0.8)]
    public void A_tiny_part_is_seen_at_default_sensitivity(int size, byte shade, double brightness)
    {
        var current = WithObject(EmptyPlate(brightness, seed: 5), 71, 72, size, size, shade);
        var result = PlateComparison.Compare(EmptyPlate(), current, Defaults);

        Assert.True(result.ChangedPercent < PlateComparison.ThresholdPercent(Defaults.Sensitivity));
        Assert.Equal(PlateVerdict.ObjectSeen, result.Verdict);
    }

    [Fact]
    public void Isolated_bright_camera_pixels_do_not_look_like_a_small_object()
    {
        var current = EmptyPlate(seed: 2);
        current[70 * W + 70] = 255;
        current[75 * W + 75] = 255;
        current[90 * W + 80] = 255;

        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(EmptyPlate(), current, Defaults).Verdict);
    }

    [Theory]
    [InlineData(90)]
    [InlineData(166)]
    public void The_detailed_frame_detects_a_thin_object_lost_at_the_old_resolution(byte shade)
    {
        const int width = PlateComparison.DetailWidth, height = PlateComparison.DetailHeight;
        var reference = Enumerable.Repeat((byte)128, width * height).ToArray();
        var current = (byte[])reference.Clone();
        const int x = 320, y = 240;
        // A short shaft and a wider head, just a few pixels across in the camera image.
        for (var row = 0; row < 2; row++)
            current.AsSpan((y + row) * width + x, 7).Fill(shade);
        current.AsSpan((y - 1) * width + x, 2).Fill(shade);
        current.AsSpan((y + 2) * width + x, 2).Fill(shade);

        var smallReference = Enumerable.Repeat((byte)128, W * H).ToArray();
        var smallCurrent = new byte[W * H];
        for (var row = 0; row < H; row++)
            for (var col = 0; col < W; col++)
            {
                var sum = 0;
                for (var dy = 0; dy < 4; dy++)
                    for (var dx = 0; dx < 4; dx++)
                        sum += current[(row * 4 + dy) * width + col * 4 + dx];
                smallCurrent[row * W + col] = (byte)(sum / 16);
            }

        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(smallReference, smallCurrent, Defaults).Verdict);
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(reference, current, Defaults).Verdict);
    }

    [Fact]
    public void The_detailed_frame_ignores_exposure_changes_and_isolated_noise()
    {
        const int width = PlateComparison.DetailWidth, height = PlateComparison.DetailHeight;
        var reference = Enumerable.Repeat((byte)128, width * height).ToArray();
        var current = Enumerable.Repeat((byte)102, reference.Length).ToArray();
        current[240 * width + 320] = 235;
        current[240 * width + 322] = 235;
        current[242 * width + 321] = 235;

        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(reference, current, Defaults).Verdict);
    }

    [Fact]
    public void Only_the_plate_area_counts()
    {
        // Something in the top-left corner, outside the default plate area (the frame edge, a cable).
        var outside = PlateComparison.Compare(EmptyPlate(), WithObject(EmptyPlate(seed: 7), 0, 0, 15, 15), Defaults);
        Assert.Equal(PlateVerdict.Empty, outside.Verdict);
    }

    [Fact]
    public void A_trapezoid_counts_only_changes_inside_its_outline()
    {
        var settings = Defaults with { Zone = [new(0.4, 0.25), new(0.6, 0.25), new(0.8, 0.85), new(0.2, 0.85)] };
        var reference = EmptyPlate();
        var outside = WithObject(reference, 34, 41, 18, 10);
        var inside = WithObject(reference, 77, 62, 3, 3);

        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(reference, outside, Defaults).Verdict);
        Assert.Equal(new PlateComparisonResult(PlateVerdict.Empty, 0), PlateComparison.Compare(reference, outside, settings));
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(reference, inside, settings).Verdict);
    }

    [Fact]
    public void Changes_just_outside_the_zone_do_not_bleed_through_blurring()
    {
        var settings = Defaults with { Zone = [new(0.2, 0.2), new(0.5, 0.2), new(0.5, 0.8), new(0.2, 0.8)] };
        var reference = EmptyPlate();
        var outside = WithObject(reference, W / 2, 30, 20, 50, shade: 255);

        Assert.Equal(new PlateComparisonResult(PlateVerdict.Empty, 0), PlateComparison.Compare(reference, outside, settings));
    }

    [Fact]
    public void A_zone_with_crossing_sides_cannot_confirm_an_empty_plate()
    {
        var settings = Defaults with { Zone = [new(0.2, 0.2), new(0.8, 0.85), new(0.2, 0.8), new(0.65, 0.2)] };
        var reference = EmptyPlate();

        Assert.Equal(PlateVerdict.Unknown, PlateComparison.Compare(reference, reference, settings).Verdict);
    }

    [Fact]
    public void Lower_sensitivity_ignores_a_tiny_change()
    {
        var reference = EmptyPlate();
        var speck = WithObject(EmptyPlate(seed: 8), 80, 80, 3, 3);
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(reference, speck, Defaults with { Sensitivity = 10 }).Verdict);
        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(reference, speck, Defaults with { Sensitivity = 1 }).Verdict);
    }

    // Real frames from a Kobra S1 Max's own camera: a small black part on the textured plate, the
    // same scene a few seconds later, and the empty plate after taking the part off.
    private static byte[] Fixture(string name) => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", $"plate-s1max-{name}.gray"));

    // The same empty plate at Z 10.2 on a S1 Max: calibrated on a sunny afternoon (the window on
    // the left makes that side of the plate up to 6 times brighter) and checked in the evening
    // under the printer's lamp. The zone is the one the app followed to this height.
    private static readonly PlateZonePoint[] SunlightZone =
    [
        new(0.1806, 0.2601), new(0.5108, 0.2619), new(0.8042, 0.3424), new(0.3929, 0.5602),
        new(0.0000, 0.6051), new(0.0000, 0.4503), new(0.1223, 0.3069),
    ];

    [Fact]
    public void An_empty_plate_in_other_light_than_its_calibration_is_empty()
    {
        var result = PlateComparison.Compare(Fixture("sunlight-z10"), Fixture("evening-z10"), Defaults with { Zone = SunlightZone });

        Assert.Equal(PlateVerdict.Empty, result.Verdict);
    }

    [Theory]
    [InlineData(300, 200, 30, 25, 40)]   // a dark part in the middle
    [InlineData(150, 220, 12, 12, 200)]  // a small light part
    [InlineData(250, 170, 80, 60, 35)]   // a large dark part
    [InlineData(200, 230, 6, 6, 0)]      // a tiny black part
    public void A_part_is_still_seen_when_the_light_differs_from_the_calibration(int x0, int y0, int width, int height, byte shade)
    {
        var current = Fixture("evening-z10");
        for (var y = y0; y < y0 + height; y++)
            for (var x = x0; x < x0 + width; x++)
                current[y * PlateComparison.DetailWidth + x] = shade;

        var result = PlateComparison.Compare(Fixture("sunlight-z10"), current, Defaults with { Zone = SunlightZone });

        Assert.Equal(PlateVerdict.ObjectSeen, result.Verdict);
    }

    [Fact]
    public void A_real_part_on_the_plate_is_seen_and_camera_noise_is_not()
    {
        var withPart = PlateComparison.Compare(Fixture("empty"), Fixture("part"), Defaults);
        Assert.Equal(PlateVerdict.ObjectSeen, withPart.Verdict);
        // The empty plate as reference, then the part put back somewhere else.
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(Fixture("empty"), Fixture("part-put-back"), Defaults).Verdict);
        var sameScene = PlateComparison.Compare(Fixture("part"), Fixture("part-again"), Defaults);
        Assert.Equal(PlateVerdict.Empty, sameScene.Verdict);
        Assert.Equal(0, sameScene.ChangedPercent);
    }

    [Theory]
    [InlineData(1.0, 3, 10)]
    [InlineData(0.94, 6, 12)]
    public void The_empty_plate_can_shift_without_hiding_a_small_part(double zoom, int dx, int dy)
    {
        var empty = Fixture("empty");
        var shifted = ShiftPlate(empty, W, H, zoom, dx, dy);
        var zone = Defaults with { Left = 0.17, Top = 0.20, Right = 0.83, Bottom = 0.83 };
        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(empty, shifted, zone).Verdict);
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(empty, WithObject(shifted, 74, 73, 3, 3), zone).Verdict);
    }

    [Fact]
    public void A_shifted_detailed_frame_still_detects_a_thin_object()
    {
        const int width = PlateComparison.DetailWidth, height = PlateComparison.DetailHeight;
        var fixture = Fixture("empty");
        var empty = new byte[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                empty[y * width + x] = fixture[y / 4 * W + x / 4];

        var shifted = ShiftPlate(empty, width, height, 1, 12, 40);
        var zone = Defaults with { Left = 0.17, Top = 0.20, Right = 0.83, Bottom = 0.83 };
        Assert.Equal(PlateVerdict.Empty, PlateComparison.Compare(empty, shifted, zone).Verdict);
        for (var y = 240; y < 242; y++)
            shifted.AsSpan(y * width + 320, 7).Fill(230);
        Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(empty, shifted, zone).Verdict);
    }

    [Fact]
    public void A_shift_that_takes_the_detection_zone_out_of_view_cannot_confirm_the_plate()
    {
        var empty = Fixture("empty");
        var shifted = ShiftPlate(empty, W, H, 1, 3, 15);
        Assert.Equal(PlateVerdict.Unknown, PlateComparison.Compare(empty, shifted, Defaults).Verdict);
    }

    // A real detailed frame of the textured plate (S1 Max), the plate a fraction of a mm off the
    // height of its reference: a shift of up to a few pixels and a slight zoom, resampled.
    private static byte[] OffHeight(byte[] frame, double zoom, double dx, double dy)
    {
        const int width = PlateComparison.DetailWidth, height = PlateComparison.DetailHeight;
        var result = new byte[frame.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((x - dx - width / 2.0) / (1 + zoom) + width / 2.0, 0, width - 1.001);
                var sy = Math.Clamp((y - dy - height / 2.0) / (1 + zoom) + height / 2.0, 0, height - 1.001);
                int x0 = (int)sx, y0 = (int)sy;
                double fx = sx - x0, fy = sy - y0;
                var value = frame[y0 * width + x0] * (1 - fx) * (1 - fy) + frame[y0 * width + x0 + 1] * fx * (1 - fy) +
                    frame[(y0 + 1) * width + x0] * (1 - fx) * fy + frame[(y0 + 1) * width + x0 + 1] * fx * fy;
                result[y * width + x] = (byte)Math.Round(value);
            }
        return result;
    }

    private static readonly PlateCheckSettings DetailZone = Defaults with { Left = 0.2, Top = 0.32, Right = 0.75, Bottom = 0.62 };

    [Theory]
    [InlineData(0, 0.5, 0.5)]
    [InlineData(0, 0, 1)]
    [InlineData(0.002, 0.75, 1.5)]
    [InlineData(0.004, 1, 2)]
    [InlineData(0.004, 1.5, 3)]
    public void The_real_textured_plate_slightly_off_its_reference_height_is_empty(double zoom, double dx, double dy)
    {
        var empty = Fixture("empty-detail");
        var result = PlateComparison.Compare(empty, OffHeight(empty, zoom, dx, dy), DetailZone);
        Assert.Equal(PlateVerdict.Empty, result.Verdict);
    }

    [Theory]
    [InlineData(4, 140)]
    [InlineData(8, 20)]
    [InlineData(16, 110)]
    public void An_object_on_the_real_plate_is_seen_when_the_plate_is_slightly_off(int size, byte shade)
    {
        var empty = Fixture("empty-detail");
        foreach (var (x0, y0) in new[] { (200, 180), (300, 220), (420, 175) })
            foreach (var shift in new[] { 0, 0.5, 1, 1.5 })
            {
                var frame = OffHeight(empty, 0.002, shift / 2, shift);
                for (var y = y0; y < y0 + size; y++)
                    frame.AsSpan(y * PlateComparison.DetailWidth + x0, size).Fill(shade);
                Assert.Equal(PlateVerdict.ObjectSeen, PlateComparison.Compare(empty, frame, DetailZone).Verdict);
            }
    }

    [Fact]
    public void A_check_compares_with_the_one_picture_nearest_its_height()
    {
        double[] calibrated = [.. Enumerable.Range(2, 300).Select(z => z + 0.03)];
        Assert.Equal((PlateCheckService.ReferenceKind.Height, 117.03),
            PlateCheckService.ChooseReference(116.7, 10.2, calibrated));
        Assert.Equal((PlateCheckService.ReferenceKind.Height, 2.03),
            PlateCheckService.ChooseReference(0.4, 10.2, calibrated));
    }

    private static byte[] ShiftPlate(byte[] empty, int width, int height, double zoom, int dx, int dy)
    {
        var shifted = new byte[empty.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var sx = Math.Clamp((int)Math.Round((x - dx) / zoom), 0, width - 1);
                var sy = Math.Clamp((int)Math.Round((y - dy) / zoom), 0, height - 1);
                shifted[y * width + x] = empty[sy * width + sx];
            }
        return shifted;
    }

    [Fact]
    public void An_object_warning_requires_a_check_from_the_current_wait()
    {
        var now = DateTimeOffset.UtcNow;
        var seen = new PlateCheckResult(PlateCheckResult.Object, 2, now);
        Assert.Equal(PlateCheckService.ObjectOnBuildPlate,
            PlateCheckService.BuildPlateBlockReason(seen, now.AddSeconds(-1), now.AddSeconds(-10)));
        Assert.Equal(PlateCheckService.PlateNotConfirmed,
            PlateCheckService.BuildPlateBlockReason(seen, now.AddSeconds(1), now.AddSeconds(-10)));
        Assert.Equal(PlateCheckService.PlateNotConfirmed,
            PlateCheckService.BuildPlateBlockReason(seen, now.AddSeconds(-10), now.AddSeconds(1)));
    }

    [Fact]
    public void A_check_uses_the_reference_taken_at_the_same_plate_height()
    {
        Assert.Equal((PlateCheckService.ReferenceKind.Height, 250.4),
            PlateCheckService.ChooseReference(250.36, 12, [12, 250.4, 180]));
        Assert.Equal((PlateCheckService.ReferenceKind.Height, 12.0),
            PlateCheckService.ChooseReference(13.5, 250, [12, 250]));
    }

    [Fact]
    public void A_reference_at_another_height_is_not_compared()
    {
        // The plate sank after a print: the empty plate looks different there.
        Assert.Equal((PlateCheckService.ReferenceKind.OtherHeight, 12.0),
            PlateCheckService.ChooseReference(250.36, 12, [12]));
    }

    [Fact]
    public void Without_a_known_height_the_main_reference_is_used()
    {
        Assert.Equal(PlateCheckService.ReferenceKind.Main, PlateCheckService.ChooseReference(null, 12, [12]).Kind);
        // A reference from an older version has no height.
        Assert.Equal(PlateCheckService.ReferenceKind.Main, PlateCheckService.ChooseReference(250, null, []).Kind);
    }

    [Fact]
    public void Frames_of_the_wrong_size_cannot_be_compared()
    {
        var result = PlateComparison.Compare(EmptyPlate(), new byte[100], Defaults);
        Assert.Equal(PlateVerdict.Unknown, result.Verdict);
    }

    [Fact]
    public void Settings_are_kept_within_range()
    {
        var odd = new PlateCheckSettings(Left: -1, Top: 0.9, Right: 0.5, Bottom: 2, Sensitivity: 40).Normalized();
        Assert.InRange(odd.Left, 0, 1);
        Assert.True(odd.Right > odd.Left);
        Assert.True(odd.Bottom > odd.Top);
        Assert.InRange(odd.Sensitivity, 1, 10);
    }
}
