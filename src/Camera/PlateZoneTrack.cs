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
/// Patches of the plate's texture all over the zone are matched between pictures (normalised
/// cross-correlation, to a fraction of a pixel). Each corner of the zone then moves the way the
/// patches near it moved (a local affine fit, weighted by distance): the camera's perspective and
/// wide-angle lens make the back of the plate move much less than the front, so one move for the
/// whole plate would leave the corners further behind with every step.
/// The plate moves 1 to 2 pixels per mm, so each picture is compared with a key picture further
/// back; once a corner has moved KeyMove pixels the latest picture becomes the new key.
/// </summary>
internal static class PlateZoneFollower
{
    private const int Radius = 7;              // patch of 15 x 15 pixels
    private const int Search = 6;              // pixels around the predicted position
    private const int Columns = 14, Rows = 10;
    private const double KeyMove = 12;         // pixels
    private const double MinTexture = 6;       // standard deviation of a patch
    private const double MinScore = 0.75;
    private const double Reach = 45;           // pixels: how far a patch counts for a corner (sigma)
    private const double Disagree = 1.5;       // pixels from its neighbours' move: not on the plate
    private const int MinMatches = 8;
    private const double NearbyEnough = 3;     // patches (weighted) for the local fit alone
    private const double OffPlane = 2.5;       // pixels off the plate's move: not on the plate
    private const double Inset = 0.04;         // keep patches this far inside the zone's edge

    private readonly record struct Patch(double X, double Y, double ToX, double ToY);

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
            var key = new Key(Valid(frame(sorted[start])), zone, width, height);
            Key? previous = null;                // the last picture that matched, as a key
            var lastZone = zone;
            for (var i = start + direction; i >= 0 && i < sorted.Count; i += direction)
            {
                var current = Valid(frame(sorted[i]));
                var moved = current == null ? null : key.Follow(current);
                if (moved == null && current != null && previous?.Follow(current) is { } retry)
                {
                    // Too far from the key: continue from the last picture that matched.
                    key = previous;
                    moved = retry;
                }
                if (moved == null)
                {
                    lost.Add(Tenths(sorted[i]));
                    result[Tenths(sorted[i])] = PlateZone.Clip(lastZone);
                    continue;
                }
                result[Tenths(sorted[i])] = PlateZone.Clip(moved);
                lastZone = moved;
                previous = new Key(current, moved, width, height);
                if (Displacement(key.Zone, moved, width, height) > KeyMove) key = previous;
            }
        }
        return new(zoneZ, zone, result, [.. lost.Order()]);

        byte[]? Valid(byte[]? f) => f?.Length == width * height ? f : null;
    }

    // A picture to match the next ones with: its zone, and the textured patches inside it with
    // where each was found last (the start of the next search).
    private sealed class Key
    {
        private readonly byte[]? _frame;
        private readonly int _width, _height;
        private readonly (int X, int Y)[] _patches;
        private readonly (double X, double Y)?[] _last;

        public PlateZonePoint[] Zone { get; }

        public Key(byte[]? frame, PlateZonePoint[] zone, int width, int height)
        {
            (_frame, Zone, _width, _height) = (frame, zone, width, height);
            _patches = frame == null ? [] : Patches(frame, zone, width, height);
            _last = new (double, double)?[_patches.Length];
        }

        /// <summary>The zone in the other picture, or null when too few patches match.</summary>
        public PlateZonePoint[]? Follow(byte[] other)
        {
            if (_frame == null) return null;
            var matches = new List<Patch>();
            var found = new (double X, double Y)?[_patches.Length];
            for (var i = 0; i < _patches.Length; i++)
            {
                var (x, y) = _patches[i];
                var (px, py) = _last[i] ?? Predict(x, y, matches);
                if (Match(_frame, other, _width, _height, x, y, (int)Math.Round(px), (int)Math.Round(py)) is not { } at) continue;
                found[i] = at;
                matches.Add(new(x, y, at.X, at.Y));
            }
            var agreeing = Agreeing(matches);
            // Only what moves with the plate as a whole: a patch on the printer behind it (the
            // zone a little off the plate) stays put and would hold the corner back.
            var (plane, onPlate) = Homography.FitRobust(agreeing);
            if (plane == null || onPlate.Count < MinMatches) return null;
            agreeing = onPlate;
            for (var i = 0; i < found.Length; i++) _last[i] = found[i];
            return [.. Zone.Select(p =>
            {
                var (x, y) = MapPoint(agreeing, plane, p.X * _width, p.Y * _height);
                return new PlateZonePoint(x / _width, y / _height);
            })];
        }

        // Where a patch is expected: moved like the patches found so far, or not at all.
        private static (double X, double Y) Predict(int x, int y, List<Patch> matches) =>
            matches.Count >= 3 ? Map(matches, x, y) : (x, y);
    }

    // x' = (h0 x + h1 y + h2) / (h6 x + h7 y + 1), y' = (h3 x + h4 y + h5) / (same): how a plane
    // moves in a picture. Fitted by least squares around the centre of the patches.
    private sealed class Homography
    {
        private readonly double[] _h;
        private readonly double _cx, _cy, _scale;

        private Homography(double[] h, double cx, double cy, double scale) => (_h, _cx, _cy, _scale) = (h, cx, cy, scale);

        public (double X, double Y) Apply(double x, double y)
        {
            var (u, v) = ((x - _cx) / _scale, (y - _cy) / _scale);
            var w = _h[6] * u + _h[7] * v + 1;
            if (Math.Abs(w) < 1e-6) return (x, y);
            return ((_h[0] * u + _h[1] * v + _h[2]) / w * _scale + _cx, (_h[3] * u + _h[4] * v + _h[5]) / w * _scale + _cy);
        }

        /// <summary>Fitted, then refitted without the patches more than OffPlane pixels off it.</summary>
        public static (Homography? Plane, List<Patch> Inliers) FitRobust(List<Patch> patches)
        {
            var inliers = patches;
            Homography? plane = null;
            for (var round = 0; round < 4; round++)
            {
                plane = Fit(inliers);
                if (plane == null) return (null, []);
                var kept = patches.Where(p =>
                {
                    var (x, y) = plane.Apply(p.X, p.Y);
                    return Math.Abs(x - p.ToX) <= OffPlane && Math.Abs(y - p.ToY) <= OffPlane;
                }).ToList();
                if (kept.Count == inliers.Count) break;
                inliers = kept;
            }
            return (plane, inliers);
        }

        public static Homography? Fit(List<Patch> patches)
        {
            if (patches.Count < 8) return null;
            var cx = patches.Average(p => p.X);
            var cy = patches.Average(p => p.Y);
            var scale = Math.Max(1, patches.Average(p => Math.Sqrt((p.X - cx) * (p.X - cx) + (p.Y - cy) * (p.Y - cy))));
            var ata = new double[8, 8];
            var atb = new double[8];
            foreach (var p in patches)
            {
                var (x, y) = ((p.X - cx) / scale, (p.Y - cy) / scale);
                var (u, v) = ((p.ToX - cx) / scale, (p.ToY - cy) / scale);
                Add([x, y, 1, 0, 0, 0, -x * u, -y * u], u);
                Add([0, 0, 0, x, y, 1, -x * v, -y * v], v);
            }
            var h = SolveLinear(ata, atb);
            return h == null ? null : new(h, cx, cy, scale);

            void Add(double[] row, double target)
            {
                for (var i = 0; i < 8; i++)
                {
                    atb[i] += row[i] * target;
                    for (var j = 0; j < 8; j++) ata[i, j] += row[i] * row[j];
                }
            }
        }

        // Gaussian elimination with partial pivoting; null when singular.
        private static double[]? SolveLinear(double[,] a, double[] b)
        {
            var n = b.Length;
            for (var col = 0; col < n; col++)
            {
                var pivot = col;
                for (var row = col + 1; row < n; row++)
                    if (Math.Abs(a[row, col]) > Math.Abs(a[pivot, col])) pivot = row;
                if (Math.Abs(a[pivot, col]) < 1e-9) return null;
                for (var j = 0; j < n; j++) (a[col, j], a[pivot, j]) = (a[pivot, j], a[col, j]);
                (b[col], b[pivot]) = (b[pivot], b[col]);
                for (var row = col + 1; row < n; row++)
                {
                    var f = a[row, col] / a[col, col];
                    for (var j = col; j < n; j++) a[row, j] -= f * a[col, j];
                    b[row] -= f * b[col];
                }
            }
            var x = new double[n];
            for (var row = n - 1; row >= 0; row--)
            {
                var sum = b[row];
                for (var j = row + 1; j < n; j++) sum -= a[row, j] * x[j];
                x[row] = sum / a[row, row];
            }
            return x;
        }
    }

    // Patch centres on a grid over the zone, each patch wholly inside it and textured enough.
    private static (int X, int Y)[] Patches(byte[] frame, PlateZonePoint[] zone, int width, int height)
    {
        var inside = PlateZone.Clip(PlateZone.Shrink(zone, Inset));
        if (inside.Length < 3) return [];
        var (left, top, right, bottom, mask) = PlateZone.Mask(inside, width, height);
        var margin = Radius + Search + 1;
        var patches = new List<(int, int)>();
        for (var row = 0; row < Rows; row++)
            for (var column = 0; column < Columns; column++)
            {
                var x = left + (right - left) * (2 * column + 1) / (2 * Columns);
                var y = top + (bottom - top) * (2 * row + 1) / (2 * Rows);
                if (x < margin || y < margin || x >= width - margin || y >= height - margin) continue;
                if (!mask[(y - Radius) * width + x - Radius] || !mask[(y - Radius) * width + x + Radius] ||
                    !mask[(y + Radius) * width + x - Radius] || !mask[(y + Radius) * width + x + Radius]) continue;
                if (Texture(frame, width, x, y) >= MinTexture) patches.Add((x, y));
            }
        return [.. patches];
    }

    // Matches that move like their neighbours; the others are on something else than the plate
    // (or matched the wrong grain).
    private static List<Patch> Agreeing(List<Patch> matches)
    {
        if (matches.Count < MinMatches) return [];
        var agreeing = new List<Patch>();
        foreach (var m in matches)
        {
            var neighbours = matches.Where(o => o != m)
                .OrderBy(o => (o.X - m.X) * (o.X - m.X) + (o.Y - m.Y) * (o.Y - m.Y)).Take(6).ToList();
            var dx = Median(neighbours.Select(o => o.ToX - o.X));
            var dy = Median(neighbours.Select(o => o.ToY - o.Y));
            if (Math.Abs(m.ToX - m.X - dx) <= Disagree && Math.Abs(m.ToY - m.Y - dy) <= Disagree) agreeing.Add(m);
        }
        return agreeing;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1
            ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    // Near enough patches the local fit; where the plate has no texture nearby (a reflection of
    // the light, say) the move of the plate as a whole, as a plane seen in perspective.
    private static (double X, double Y) MapPoint(List<Patch> patches, Homography? plane, double x, double y)
    {
        var nearby = patches.Sum(p => Math.Exp(-((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y)) / (2 * Reach * Reach)));
        if (plane is not { } h || nearby >= NearbyEnough) return Map(patches, x, y);
        var local = Map(patches, x, y);
        var global = h.Apply(x, y);
        var share = nearby / NearbyEnough;
        return (local.X * share + global.X * (1 - share), local.Y * share + global.Y * (1 - share));
    }

    // Where the point (x, y) goes: an affine fit to the patches, each weighted by its distance to
    // the point; a weighted shift when the nearby patches lie (nearly) on a line.
    private static (double X, double Y) Map(List<Patch> patches, double x, double y)
    {
        double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
        double su = 0, sxu = 0, syu = 0, sv = 0, sxv = 0, syv = 0;
        foreach (var p in patches)
        {
            var (px, py) = (p.X - x, p.Y - y);    // relative to the point, for a stable fit
            var w = Math.Exp(-(px * px + py * py) / (2 * Reach * Reach)) + 1e-9;
            var (u, v) = (p.ToX - p.X, p.ToY - p.Y);
            sw += w; sx += w * px; sy += w * py; sxx += w * px * px; sxy += w * px * py; syy += w * py * py;
            su += w * u; sxu += w * px * u; syu += w * py * u;
            sv += w * v; sxv += w * px * v; syv += w * py * v;
        }
        // Normal equations for move = c + a px + b py; at the point itself (px = py = 0) it is c.
        var m = new[,] { { sw, sx, sy }, { sx, sxx, sxy }, { sy, sxy, syy } };
        var det = Determinant(m);
        if (det > 1e-6 * sw * sw * sw * Reach * Reach * Reach * Reach)
            return (x + Solve(m, det, su, sxu, syu), y + Solve(m, det, sv, sxv, syv));
        return (x + su / sw, y + sv / sw);
    }

    // The first unknown (the move at the point) of the 3 x 3 system, by Cramer's rule.
    private static double Solve(double[,] m, double det, double r0, double r1, double r2) =>
        (r0 * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
         - m[0, 1] * (r1 * m[2, 2] - m[1, 2] * r2)
         + m[0, 2] * (r1 * m[2, 1] - m[1, 1] * r2)) / det;

    private static double Determinant(double[,] m) =>
        m[0, 0] * (m[1, 1] * m[2, 2] - m[1, 2] * m[2, 1])
        - m[0, 1] * (m[1, 0] * m[2, 2] - m[1, 2] * m[2, 0])
        + m[0, 2] * (m[1, 0] * m[2, 1] - m[1, 1] * m[2, 0]);

    private static (double X, double Y)? Match(byte[] from, byte[] to, int width, int height, int x, int y, int cx, int cy)
    {
        const int size = Search * 2 + 1;
        var margin = Radius + Search;
        if (cx < margin || cy < margin || cx >= width - margin || cy >= height - margin) return null;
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

    private static int Tenths(double z) => (int)Math.Round(z * 10);

    private static double Displacement(PlateZonePoint[] from, PlateZonePoint[] to, int width, int height) =>
        from.Zip(to).Max(pair => Math.Max(Math.Abs(pair.First.X - pair.Second.X) * width,
            Math.Abs(pair.First.Y - pair.Second.Y) * height));
}
