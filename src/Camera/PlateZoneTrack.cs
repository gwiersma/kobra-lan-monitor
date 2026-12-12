namespace KobraLanMonitor;

/// <summary>The detection zone at every calibrated height: drawn once at ZoneZ, then followed with
/// the plate through the calibration pictures. Heights maps tenths of a mm to the zone there,
/// clipped to the picture; Lost lists heights where the plate could not be followed (the zone
/// there is the one from the height before).</summary>
public record PlateZoneTrack(double ZoneZ, PlateZonePoint[] Zone, Dictionary<int, PlateZonePoint[]> Heights, int[] Lost)
{
    /// <summary>Whether this track belongs to the zone in these settings.</summary>
    public bool Matches(PlateCheckSettings settings) =>
        settings.Zone is { } zone && settings.ZoneZ is { } z && Math.Abs(z - ZoneZ) < 0.05 && zone.SequenceEqual(Zone);

    /// <summary>The zone at the stored height nearest z.</summary>
    public PlateZonePoint[]? At(double z)
    {
        if (Heights.Count == 0) return null;
        var tenths = (int)Math.Round(z * 10);
        return Heights.MinBy(h => Math.Abs(h.Key - tenths)).Value;
    }
}

/// <summary>
/// Follows the plate from the height the zone was drawn at to every other calibrated height.
/// Patches of the plate's texture are matched between pictures (normalised cross-correlation, to a
/// fraction of a pixel) and an affine move is fitted to them, ignoring patches that don't agree.
/// The plate moves 1 to 2 pixels per mm, so each picture is compared with a key picture further
/// back; once the plate has moved KeyMove pixels the latest picture becomes the new key.
/// </summary>
internal static class PlateZoneFollower
{
    private const int Radius = 7;              // patch of 15 x 15 pixels
    private const int Search = 6;              // pixels around the predicted position
    private const int Columns = 8, Rows = 6;
    private const double KeyMove = 12;         // pixels
    private const double Inset = 0.12;         // the zone's edge may be on the printer rather than the plate
    private const double MinTexture = 6;       // standard deviation of a patch
    private const double MinScore = 0.75;
    private const double Tolerance = 1.0;      // pixels, for a patch to agree with the move
    private const int MinAgreeing = 8;

    /// <summary>x' = A x + B y + C, y' = D x + E y + F, in pixels.</summary>
    internal readonly record struct Affine(double A, double B, double C, double D, double E, double F)
    {
        public static readonly Affine Identity = new(1, 0, 0, 0, 1, 0);
        public (double X, double Y) Apply(double x, double y) => (A * x + B * y + C, D * x + E * y + F);
    }

    public static PlateZoneTrack Follow(PlateZonePoint[] zone, double zoneZ, IReadOnlyList<double> heights,
        Func<double, byte[]?> frame, int width, int height)
    {
        var sorted = heights.Order().ToList();
        var result = new Dictionary<int, PlateZonePoint[]>();
        var lost = new List<int>();
        if (sorted.Count == 0) return new(zoneZ, zone, result, []);
        var start = sorted.IndexOf(sorted.MinBy(z => Math.Abs(z - zoneZ)));
        result[Tenths(sorted[start])] = PlateZone.Clip(zone);

        foreach (var direction in new[] { 1, -1 })
        {
            var keyFrame = Valid(frame(sorted[start]));
            var keyZone = zone;                  // not clipped: a corner may come back into the picture
            var sinceKey = Affine.Identity;      // from the key to the last picture that matched
            var lastZone = zone;
            for (var i = start + direction; i >= 0 && i < sorted.Count; i += direction)
            {
                var current = Valid(frame(sorted[i]));
                if (current == null || keyFrame == null ||
                    Estimate(keyFrame, current, width, height, keyZone, sinceKey) is not { } move)
                {
                    lost.Add(Tenths(sorted[i]));
                    result[Tenths(sorted[i])] = PlateZone.Clip(lastZone);
                    continue;
                }
                var moved = Transform(keyZone, move, width, height);
                result[Tenths(sorted[i])] = PlateZone.Clip(moved);
                lastZone = moved;
                sinceKey = move;
                if (Displacement(keyZone, moved, width, height) > KeyMove)
                    (keyFrame, keyZone, sinceKey) = (current, moved, Affine.Identity);
            }
        }
        return new(zoneZ, zone, result, [.. lost.Order()]);

        byte[]? Valid(byte[]? f) => f?.Length == width * height ? f : null;
    }

    /// <summary>The move of the plate inside the zone from one picture to the other; predicted is
    /// the expected move, where the search starts. Null when too few patches agree.</summary>
    internal static Affine? Estimate(byte[] from, byte[] to, int width, int height, PlateZonePoint[] zone, Affine predicted)
    {
        var inner = PlateZone.Clip(PlateZone.Shrink(zone, Inset));
        if (inner.Length < 3) return null;
        var (left, top, right, bottom, mask) = PlateZone.Mask(inner, width, height);
        var margin = Radius + Search + 1;
        var matches = new List<(double X, double Y, double ToX, double ToY)>();
        for (var row = 0; row < Rows; row++)
            for (var column = 0; column < Columns; column++)
            {
                var x = left + (right - left) * (2 * column + 1) / (2 * Columns);
                var y = top + (bottom - top) * (2 * row + 1) / (2 * Rows);
                if (x < Radius || y < Radius || x >= width - Radius || y >= height - Radius || !mask[y * width + x]) continue;
                if (Texture(from, width, x, y) < MinTexture) continue;
                var (px, py) = predicted.Apply(x, y);
                var cx = (int)Math.Round(px);
                var cy = (int)Math.Round(py);
                if (cx < margin || cy < margin || cx >= width - margin || cy >= height - margin) continue;
                if (Match(from, to, width, x, y, cx, cy) is { } found) matches.Add((x, y, found.X, found.Y));
            }
        return Fit(matches);
    }

    private static (double X, double Y)? Match(byte[] from, byte[] to, int width, int x, int y, int cx, int cy)
    {
        const int size = Search * 2 + 1;
        var scores = new double[size * size];
        var best = double.MinValue;
        var (bx, by) = (0, 0);
        for (var dy = -Search; dy <= Search; dy++)
            for (var dx = -Search; dx <= Search; dx++)
            {
                var score = Correlation(from, to, width, x, y, cx + dx, cy + dy);
                scores[(dy + Search) * size + dx + Search] = score;
                if (score <= best) continue;
                best = score;
                (bx, by) = (dx, dy);
            }
        if (best < MinScore) return null;
        // Unique: nothing else in the window comes close to the best, away from its peak.
        for (var i = 0; i < scores.Length; i++)
            if (scores[i] > best - 0.1 && (Math.Abs(i % size - Search - bx) > 2 || Math.Abs(i / size - Search - by) > 2))
                return null;
        var at = (by + Search) * size + bx + Search;
        var subX = bx > -Search && bx < Search ? Peak(scores[at - 1], best, scores[at + 1]) : 0;
        var subY = by > -Search && by < Search ? Peak(scores[at - size], best, scores[at + size]) : 0;
        return (cx + bx + subX, cy + by + subY);
    }

    private static double Peak(double before, double at, double after)
    {
        var curve = before - 2 * at + after;
        return curve < 0 ? Math.Clamp((before - after) / (2 * curve), -0.5, 0.5) : 0;
    }

    private static double Texture(byte[] frame, int width, int x, int y)
    {
        double sum = 0, squares = 0;
        const int n = (Radius * 2 + 1) * (Radius * 2 + 1);
        for (var dy = -Radius; dy <= Radius; dy++)
            for (var dx = -Radius; dx <= Radius; dx++)
            {
                double v = frame[(y + dy) * width + x + dx];
                sum += v;
                squares += v * v;
            }
        return Math.Sqrt(Math.Max(0, squares / n - sum / n * (sum / n)));
    }

    private static double Correlation(byte[] a, byte[] b, int width, int ax, int ay, int bx, int by)
    {
        const int n = (Radius * 2 + 1) * (Radius * 2 + 1);
        long sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
        for (var y = -Radius; y <= Radius; y++)
        {
            var rowA = (ay + y) * width + ax;
            var rowB = (by + y) * width + bx;
            for (var x = -Radius; x <= Radius; x++)
            {
                int av = a[rowA + x], bv = b[rowB + x];
                sumA += av;
                sumB += bv;
                aa += av * av;
                bb += bv * bv;
                ab += av * bv;
            }
        }
        var varianceA = n * aa - sumA * sumA;
        var varianceB = n * bb - sumB * sumB;
        return varianceA <= 0 || varianceB <= 0 ? -1 : (n * ab - sumA * sumB) / Math.Sqrt((double)varianceA * varianceB);
    }

    // The affine move most patches agree with (every triple tried), refined on those patches.
    private static Affine? Fit(List<(double X, double Y, double ToX, double ToY)> matches)
    {
        if (matches.Count < MinAgreeing) return null;
        List<int> best = [];
        for (var i = 0; i < matches.Count; i++)
            for (var j = i + 1; j < matches.Count; j++)
                for (var k = j + 1; k < matches.Count; k++)
                {
                    if (Solve([matches[i], matches[j], matches[k]]) is not { } candidate) continue;
                    var agreeing = Agreeing(matches, candidate);
                    if (agreeing.Count > best.Count) best = agreeing;
                }
        if (best.Count < MinAgreeing || best.Count < matches.Count * 0.6) return null;
        var refined = Solve([.. best.Select(i => matches[i])]);
        if (refined is not { } move) return null;
        // A plate only moves and changes size a little between pictures: no mirror or shear.
        var determinant = move.A * move.E - move.B * move.D;
        return determinant is > 0.7 and < 1.4 && Math.Abs(move.B) < 0.15 && Math.Abs(move.D) < 0.15 ? move : null;
    }

    private static List<int> Agreeing(List<(double X, double Y, double ToX, double ToY)> matches, Affine move)
    {
        var agreeing = new List<int>();
        for (var i = 0; i < matches.Count; i++)
        {
            var (x, y) = move.Apply(matches[i].X, matches[i].Y);
            if (Math.Abs(x - matches[i].ToX) <= Tolerance && Math.Abs(y - matches[i].ToY) <= Tolerance) agreeing.Add(i);
        }
        return agreeing;
    }

    // Least squares for x' and y' separately: [x y 1] times (A B C) and (D E F).
    private static Affine? Solve((double X, double Y, double ToX, double ToY)[] points)
    {
        double sxx = 0, sxy = 0, sx = 0, syy = 0, sy = 0, n = points.Length;
        double xu = 0, yu = 0, u = 0, xv = 0, yv = 0, v = 0;
        foreach (var p in points)
        {
            sxx += p.X * p.X; sxy += p.X * p.Y; sx += p.X; syy += p.Y * p.Y; sy += p.Y;
            xu += p.X * p.ToX; yu += p.Y * p.ToX; u += p.ToX;
            xv += p.X * p.ToY; yv += p.Y * p.ToY; v += p.ToY;
        }
        var m = new[,] { { sxx, sxy, sx }, { sxy, syy, sy }, { sx, sy, n } };
        var det = Determinant(m);
        if (Math.Abs(det) < 1e-6 * Math.Max(1, Math.Abs(sxx * syy * n))) return null;
        var (a, b, c) = Cramer(m, det, xu, yu, u);
        var (d, e, f) = Cramer(m, det, xv, yv, v);
        return new(a, b, c, d, e, f);
    }

    private static double Determinant(double[,] m) =>
        m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
        - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
        + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);

    private static (double, double, double) Cramer(double[,] m, double det, double r0, double r1, double r2)
    {
        double[] r = [r0, r1, r2];
        var result = new double[3];
        for (var column = 0; column < 3; column++)
        {
            var copy = (double[,])m.Clone();
            for (var row = 0; row < 3; row++) copy[row, column] = r[row];
            result[column] = Determinant(copy) / det;
        }
        return (result[0], result[1], result[2]);
    }

    private static PlateZonePoint[] Transform(PlateZonePoint[] zone, Affine move, int width, int height) =>
        [.. zone.Select(p =>
        {
            var (x, y) = move.Apply(p.X * width, p.Y * height);
            return new PlateZonePoint(x / width, y / height);
        })];

    private static int Tenths(double z) => (int)Math.Round(z * 10);

    private static double Displacement(PlateZonePoint[] from, PlateZonePoint[] to, int width, int height) =>
        from.Zip(to).Max(pair => Math.Max(Math.Abs(pair.First.X - pair.Second.X) * width,
            Math.Abs(pair.First.Y - pair.Second.Y) * height));
}
