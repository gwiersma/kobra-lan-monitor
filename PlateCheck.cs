
namespace KobraLanMonitor;

/// <summary>
/// Camera check of the build plate (#81), per printer. The plate area is a rectangle as fractions of
/// the frame (0–1); sensitivity 1–10 sets how much of that area must change to count as an object.
/// Off for auto-confirm by default: the camera only advises unless the user turns that on.
/// </summary>
public record PlateCheckSettings(
    bool Enabled = true,
    bool AutoConfirm = false,
    double Left = 0.15,
    double Top = 0.25,
    double Right = 0.85,
    double Bottom = 0.95,
    int Sensitivity = 5)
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
/// Compares a frame of the plate with a reference frame of the empty plate: both small greyscale
/// images (<see cref="Width"/> × <see cref="Height"/>, one byte per pixel). No model: a blurred
/// difference inside the plate area, after evening out the overall brightness, so the printer light
/// or daylight doesn't count as an object. What fraction of changed pixels means "object" comes from
/// the sensitivity.
/// </summary>
public static class PlateComparison
{
    public const int Width = 160, Height = 120;
    private const int PixelThreshold = 28;

    /// <summary>Changed share of the plate area (in %) at which an object is reported: 2% at
    /// sensitivity 1, down to 0.05% at 10. At 5 (default) about 0.4%, roughly a 20 mm part on a
    /// 500 mm bed seen from above.</summary>
    public static double ThresholdPercent(int sensitivity) =>
        2.0 * Math.Pow(0.05 / 2.0, (Math.Clamp(sensitivity, 1, 10) - 1) / 9.0);

    public static PlateComparisonResult Compare(byte[] reference, byte[] current, PlateCheckSettings settings)
    {
        if (reference.Length != Width * Height || current.Length != Width * Height)
            return new(PlateVerdict.Unknown, 0);
        var s = settings.Normalized();
        var (x0, x1) = ((int)(s.Left * Width), Math.Max((int)(s.Left * Width) + 1, (int)(s.Right * Width)));
        var (y0, y1) = ((int)(s.Top * Height), Math.Max((int)(s.Top * Height) + 1, (int)(s.Bottom * Height)));

        var a = Blur(reference);
        var b = Blur(current);
        double meanA = 0, meanB = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++) { meanA += a[y * Width + x]; meanB += b[y * Width + x]; }
        var scale = meanB > 0 ? meanA / meanB : 1;

        var changed = 0;
        for (var y = y0; y < y1; y++)
            for (var x = x0; x < x1; x++)
                if (Math.Abs(a[y * Width + x] - b[y * Width + x] * scale) > PixelThreshold) changed++;

        var percent = 100.0 * changed / ((x1 - x0) * (y1 - y0));
        return new(percent >= ThresholdPercent(s.Sensitivity) ? PlateVerdict.ObjectSeen : PlateVerdict.Empty, Math.Round(percent, 2));
    }

    // 3 x 3 box blur: takes the sensor noise out without losing a small part.
    private static float[] Blur(byte[] frame)
    {
        var result = new float[frame.Length];
        for (var y = 0; y < Height; y++)
            for (var x = 0; x < Width; x++)
            {
                float sum = 0; var count = 0;
                for (var dy = -1; dy <= 1; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        if (nx < 0 || ny < 0 || nx >= Width || ny >= Height) continue;
                        sum += frame[ny * Width + nx]; count++;
                    }
                result[y * Width + x] = sum / count;
            }
        return result;
    }
}
