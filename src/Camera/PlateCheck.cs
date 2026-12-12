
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
    PlateZonePoint[]? Zone = null)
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
            if (!PlateZone.IsValid(zone)) return new(PlateVerdict.Unknown, 0);
            x0 = (int)(zone.Min(p => p.X) * width);
            y0 = (int)(zone.Min(p => p.Y) * height);
            x1 = (int)Math.Ceiling(zone.Max(p => p.X) * width);
            y1 = (int)Math.Ceiling(zone.Max(p => p.Y) * height);
            mask = new bool[reference.Length];
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                    mask[y * width + x] = PlateZone.Contains(zone, (x + 0.5) / width, (y + 0.5) / height);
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
        double meanA = 0, meanB = 0;
        var area = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                meanA += a[index];
                meanB += b[index];
                area++;
            }
        if (area == 0) return new(PlateVerdict.Unknown, 0);
        var scale = meanB > 0 ? meanA / meanB : 1;

        var changed = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                var target = b[index] * scale;
                if (Math.Abs(a[index] - target) <= PixelThreshold) continue;
                if (registered && WithinEdgeRange(a, width, height, x, y, mask, target, PixelThreshold)) continue;
                changed++;
            }

        var percent = 100.0 * changed / area;
        var objectSeen = percent >= ThresholdPercent(sensitivity)
            || HasLocalChange(reference, current, width, scale, sensitivity, x0, y0, x1, y1, mask, registered);
        return new(objectSeen ? PlateVerdict.ObjectSeen : PlateVerdict.Empty, Math.Round(percent, 2));
    }

    private static bool HasLocalChange(byte[] reference, byte[] current, int width, double scale, int sensitivity,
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
                var target = current[index] * scale;
                var difference = reference[index] - target;
                if (Math.Abs(difference) <= threshold) continue;
                if (registered && WithinEdgeRange(reference, width, reference.Length / width, x, y, mask, target, threshold)) continue;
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
