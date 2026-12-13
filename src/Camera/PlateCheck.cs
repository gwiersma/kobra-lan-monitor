
namespace KobraLanMonitor;

/// <summary>
/// Camera check of the build plate (#81), per printer. The plate area is a polygon or a rectangle
/// in normalized frame coordinates. Sensitivity 1–10 controls how small and faint a change can count.
/// Off for auto-confirm by default: the camera only advises unless the user turns that on.
/// </summary>
public record PlateCheckSettings(
    bool Enabled = true,
    bool AutoConfirm = false,
    double Left = 0.15,
    double Top = 0.25,
    double Right = 0.85,
    double Bottom = 0.95,
    int Sensitivity = 5,
    PlateZonePoint[]? Zone = null,
    double? ZoneZ = null)
{
    public PlateCheckSettings Normalized()
    {
        double Clamp(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0;
        var (left, top, right, bottom) = (Clamp(Left), Clamp(Top), Clamp(Right), Clamp(Bottom));
        var defaults = new PlateCheckSettings();
        if (right - left < 0.05) (left, right) = (defaults.Left, defaults.Right);
        if (bottom - top < 0.05) (top, bottom) = (defaults.Top, defaults.Bottom);
        return this with { Left = left, Top = top, Right = right, Bottom = bottom, Sensitivity = Math.Clamp(Sensitivity, 1, 10) };
    }
}

public enum PlateVerdict { Unknown, Empty, ObjectSeen }

public record PlateComparisonResult(PlateVerdict Verdict, double ChangedPercent);

/// <summary>
/// Compares greyscale frames of the plate and the empty reference (one byte per pixel). A blurred
/// difference inside the plate area, after evening out the overall brightness, so the printer light
/// or daylight doesn't count as an object. Small objects also count when neighbouring pixels in
/// the original frames change together, before blurring dilutes their contrast.
/// </summary>
public static class PlateComparison
{
    public const int Width = 160, Height = 120;
    internal const int DetailWidth = 640, DetailHeight = 480;
    private const int PixelThreshold = 28;

    /// <summary>Plate-wide change threshold (in %): 2% at sensitivity 1, about 0.4% at 5,
    /// and 0.05% at 10. Smaller local changes have their own threshold.</summary>
    public static double ThresholdPercent(int sensitivity) =>
        2.0 * Math.Pow(0.05 / 2.0, (Math.Clamp(sensitivity, 1, 10) - 1) / 9.0);

    public static PlateComparisonResult Compare(byte[] reference, byte[] current, PlateCheckSettings settings)
    {
        if (reference.Length != current.Length || reference.Length is not (Width * Height or DetailWidth * DetailHeight))
            return new(PlateVerdict.Unknown, 0);
        var detailed = reference.Length == DetailWidth * DetailHeight;
        var (width, height) = detailed ? (DetailWidth, DetailHeight) : (Width, Height);
        var s = settings.Normalized();
        var (x0, y0, x1, y1) = ((int)(s.Left * width), (int)(s.Top * height), (int)(s.Right * width), (int)(s.Bottom * height));
        bool[]? mask = null;
        if (s.Zone is { } zone)
        {
            // A zone that follows the plate may have gained corners where it was clipped to the picture.
            if (!PlateZone.IsValid(zone, PlateZone.MaxPoints + PlateZone.ClipPoints)) return new(PlateVerdict.Unknown, 0);
            (x0, y0, x1, y1, mask) = PlateZone.Mask(zone, width, height);
            // The zone follows the plate to a pixel or two: keep its edge (and what lies beyond the
            // plate there, or the plate's own lit edge) out of the comparison.
            mask = Erode(mask, width, height, detailed ? 3 : 1);
        }

        var result = ComparePixels(reference, current, width, height, s.Sensitivity, x0, y0, x1, y1, mask);
        if (result.Verdict != PlateVerdict.ObjectSeen) return result;
        if (CompareNearlyAligned(reference, current, width, height, s.Sensitivity, x0, y0, x1, y1, mask) is
            { Verdict: PlateVerdict.Empty } nearly)
            return nearly;
        var aligned = PlateAlignment.Align(reference, current, width, height, x0, y0, x1, y1, mask, out var clipped);
        if (clipped) return new(PlateVerdict.Unknown, result.ChangedPercent);
        if (aligned == null) return result;
        var registered = ComparePixels(reference, aligned, width, height, s.Sensitivity, x0, y0, x1, y1, mask, registered: true);
        return registered.Verdict == PlateVerdict.ObjectSeen || registered.ChangedPercent <= result.ChangedPercent
            ? registered : result;
    }

    /// <summary>The largest misalignment, in pixels each way, that the whole picture may have
    /// without registration: the plate a fraction of a mm off the height of its reference.</summary>
    internal const int NearShift = 2;

    // The textured plate differs a lot when the whole picture is off by a pixel or less. Tries
    // each whole-pixel shift up to NearShift with the edge tolerance for the part of a pixel left.
    // One shift for the whole picture, so an object cannot hide by matching texture nearby.
    private static PlateComparisonResult? CompareNearlyAligned(byte[] reference, byte[] current, int width, int height,
        int sensitivity, int x0, int y0, int x1, int y1, bool[]? mask)
    {
        PlateComparisonResult? best = null;
        var shifted = new byte[current.Length];
        for (var dy = -NearShift; dy <= NearShift; dy++)
            for (var dx = -NearShift; dx <= NearShift; dx++)
            {
                for (var y = 0; y < height; y++)
                {
                    var sy = Math.Clamp(y + dy, 0, height - 1);
                    for (var x = 0; x < width; x++)
                        shifted[y * width + x] = current[sy * width + Math.Clamp(x + dx, 0, width - 1)];
                }
                var result = ComparePixels(reference, shifted, width, height, sensitivity, x0, y0, x1, y1, mask, registered: true);
                if (result.Verdict == PlateVerdict.Empty) return result;
                if (best == null || result.ChangedPercent < best.ChangedPercent) best = result;
            }
        return best;
    }

    private static PlateComparisonResult ComparePixels(byte[] reference, byte[] current, int width, int height,
        int sensitivity, int x0, int y0, int x1, int y1, bool[]? mask, bool registered = false)
    {
        var a = Blur(reference, width, height, mask);
        var b = Blur(current, width, height, mask);
        var area = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                if (mask == null || mask[y * width + x]) area++;
        if (area == 0) return new(PlateVerdict.Unknown, 0);
        var scale = GainField(a, b, width, height, mask, x0, y0, x1, y1);

        var changed = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                var target = b[index] * scale[index];
                var tolerance = PixelThreshold * Loosen(scale[index]);
                if (Math.Abs(a[index] - target) <= tolerance) continue;
                if (registered && WithinEdgeRange(a, width, height, x, y, mask, target, tolerance)) continue;
                changed++;
            }

        var percent = 100.0 * changed / area;
        var objectSeen = percent >= ThresholdPercent(sensitivity)
            || HasLocalChange(reference, current, width, scale, sensitivity, x0, y0, x1, y1, mask, registered);
        return new(objectSeen ? PlateVerdict.ObjectSeen : PlateVerdict.Empty, Math.Round(percent, 2));
    }

    private static bool HasLocalChange(byte[] reference, byte[] current, int width, float[] scale, int sensitivity,
        int x0, int y0, int x1, int y1, bool[]? mask, bool registered)
    {
        var detailed = width == DetailWidth;
        var smallestPatchSensitivity = detailed ? 8 : 5;
        var size = sensitivity >= smallestPatchSensitivity ? 2 : sensitivity >= 4 ? 3 : 4;
        // A thin object can fill only two columns of a three-pixel patch.
        var minimum = detailed && size == 3 ? 6 : size * size;
        var threshold = 44 - 2.5 * (sensitivity - 1);
        if (detailed) threshold -= 6;
        var changes = new sbyte[reference.Length];
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                var target = current[index] * scale[index];
                var tolerance = threshold * Loosen(scale[index]);
                var difference = reference[index] - target;
                if (Math.Abs(difference) <= tolerance) continue;
                if (registered && WithinEdgeRange(reference, width, reference.Length / width, x, y, mask, target, tolerance)) continue;
                changes[index] = (sbyte)Math.Sign(difference);
            }

        // Require a group of pixels changing in the same direction.
        for (var y = y0; y <= y1 - size; y++)
            for (var x = x0; x <= x1 - size; x++)
            {
                var brighter = 0;
                var darker = 0;
                for (var dy = 0; dy < size; dy++)
                    for (var dx = 0; dx < size; dx++)
                    {
                        var direction = changes[(y + dy) * width + x + dx];
                        if (direction > 0) darker++;
                        else if (direction < 0) brighter++;
                    }

                if (brighter >= minimum || darker >= minimum) return true;
            }
        return false;
    }

    // Resampling can move a sharp edge by a pixel even when the plate is registered. Ignore
    // edge residuals explained by adjacent reference values; a new shade on a flat area still counts.
    private static bool WithinEdgeRange<T>(T[] reference, int width, int height, int x, int y, bool[]? mask,
        double target, double threshold) where T : System.Numerics.INumber<T>
    {
        var minimum = double.PositiveInfinity;
        var maximum = double.NegativeInfinity;
        for (var ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
            for (var nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
            {
                var index = ny * width + nx;
                if (mask != null && !mask[index]) continue;
                var shade = double.CreateChecked(reference[index]);
                minimum = Math.Min(minimum, shade);
                maximum = Math.Max(maximum, shade);
            }
        return maximum - minimum >= 18 && target >= minimum - threshold && target <= maximum + threshold;
    }

    /// <summary>Per pixel, what the current picture is multiplied by to match the reference's
    /// light. The light changes over the plate between a sunny afternoon and an evening under the
    /// printer's lamp (up to 6 times brighter near a window), so one factor for the whole picture
    /// leaves most of the plate "changed". The median ratio per block of 32 x 32 pixels (an object
    /// covering less than half a block does not move it), smoothed between the block centres.
    /// Where the current picture is much darker, its noise is multiplied too, so the comparison
    /// allows that much more difference there.</summary>
    internal static float[] GainField(float[] reference, float[] current, int width, int height, bool[]? mask,
        int x0, int y0, int x1, int y1)
    {
        var block = width == DetailWidth ? 32 : 8;
        var (columns, rows) = ((width + block - 1) / block, (height + block - 1) / block);
        var logGain = new double[columns * rows];
        var known = new bool[columns * rows];
        var a = new List<float>(block * block);
        var b = new List<float>(block * block);
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
            {
                a.Clear();
                b.Clear();
                for (var y = Math.Max(y0, row * block); y < Math.Min(y1, (row + 1) * block); y++)
                    for (var x = Math.Max(x0, column * block); x < Math.Min(x1, (column + 1) * block); x++)
                    {
                        var index = y * width + x;
                        if (mask != null && !mask[index]) continue;
                        a.Add(reference[index]);
                        b.Add(current[index]);
                    }
                if (a.Count < block * block / 8) continue;
                var gain = Math.Clamp(Median(a) / Math.Max(Median(b), 1), 1.0 / 8, 8);
                logGain[row * columns + column] = Math.Log(gain);
                known[row * columns + column] = true;
            }

        var scale = new float[width * height];
        if (!known.Contains(true))
        {
            Array.Fill(scale, 1f);
            return scale;
        }
        // Blocks with too little of the zone take the nearest block that has enough.
        var filled = (double[])logGain.Clone();
        for (var i = 0; i < filled.Length; i++)
        {
            if (known[i]) continue;
            var best = int.MaxValue;
            for (var j = 0; j < filled.Length; j++)
            {
                if (!known[j]) continue;
                var (dx, dy) = (i % columns - j % columns, i / columns - j / columns);
                if (dx * dx + dy * dy >= best) continue;
                best = dx * dx + dy * dy;
                filled[i] = logGain[j];
            }
        }
        for (var y = 0; y < height; y++)
        {
            var fy = Math.Clamp((y + 0.5) / block - 0.5, 0, rows - 1);
            var r0 = (int)fy;
            var r1 = Math.Min(r0 + 1, rows - 1);
            var ty = fy - r0;
            for (var x = 0; x < width; x++)
            {
                var fx = Math.Clamp((x + 0.5) / block - 0.5, 0, columns - 1);
                var c0 = (int)fx;
                var c1 = Math.Min(c0 + 1, columns - 1);
                var tx = fx - c0;
                var value = filled[r0 * columns + c0] * (1 - ty) * (1 - tx) + filled[r0 * columns + c1] * (1 - ty) * tx
                    + filled[r1 * columns + c0] * ty * (1 - tx) + filled[r1 * columns + c1] * ty * tx;
                scale[y * width + x] = (float)Math.Exp(value);
            }
        }
        return scale;
    }

    // A dimmer picture brightened by more than a quarter brings its noise along.
    private static double Loosen(float gain) => Math.Max(1, gain / 1.25);

    private static double Median(List<float> values)
    {
        values.Sort();
        var middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2.0;
    }

    private static bool[] Erode(bool[] mask, int width, int height, int radius)
    {
        var result = new bool[mask.Length];
        for (var y = radius; y < height - radius; y++)
            for (var x = radius; x < width - radius; x++)
            {
                var inside = true;
                for (var dy = -radius; dy <= radius && inside; dy++)
                    for (var dx = -radius; dx <= radius && inside; dx++)
                        inside = mask[(y + dy) * width + x + dx];
                result[y * width + x] = inside;
            }
        return result;
    }

    // 3 x 3 box blur: takes the sensor noise out without losing a small part.
    private static float[] Blur(byte[] frame, int width, int height, bool[]? mask)
    {
        var result = new float[frame.Length];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                float sum = 0; var count = 0;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= width || ny >= height) continue;
                        var neighbour = ny * width + nx;
                        if (mask != null && !mask[neighbour]) continue;
                        sum += frame[neighbour]; count++;
                    }
                result[index] = sum / count;
            }
        return result;
    }
}
