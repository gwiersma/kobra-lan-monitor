namespace KobraLanMonitor;

/// <summary>Registers a shifted plate using distinctive marks distributed across the empty reference.</summary>
internal static class PlateAlignment
{
    private const int Radius = 3;
    private const int SearchX = 14, SearchY = 22;
    private const double MinScale = 0.82, MaxScale = 1.18;

    private record struct Match(int X, int Y, int CurrentX, int CurrentY);
    private record struct Transform(double ScaleX, double ScaleY, double OffsetX, double OffsetY)
    {
        public double X(double x) => x * ScaleX + OffsetX;
        public double Y(double y) => y * ScaleY + OffsetY;
    }

    public static byte[]? Align(byte[] reference, byte[] current, int width, int height,
        int left, int top, int right, int bottom, bool[]? mask, out bool clipped)
    {
        clipped = false;
        var step = width / PlateComparison.Width;
        var smallReference = Downsample(reference, width, height, step);
        var smallCurrent = Downsample(current, width, height, step);
        var matches = FindMatches(smallReference, smallCurrent, width, step, left, top, right, bottom, mask);
        if (Fit(matches, (right - left) / step, (bottom - top) / step) is not { } transform)
            return null;

        // A negligible change is normal camera noise; keep the original pixels.
        var minX = left / (double)step;
        var maxX = (right - 1) / (double)step;
        var minY = top / (double)step;
        var maxY = (bottom - 1) / (double)step;
        var displacement = new[] { transform.X(minX) - minX, transform.X(maxX) - maxX,
            transform.Y(minY) - minY, transform.Y(maxY) - maxY }.Max(Math.Abs);
        if (displacement < 1.5) return null;

        var aligned = new byte[current.Length];
        var offset = (step - 1) * 0.5;
        for (var y = Math.Max(0, top - 1); y < Math.Min(height, bottom + 1); y++)
            for (var x = Math.Max(0, left - 1); x < Math.Min(width, right + 1); x++)
            {
                var index = y * width + x;
                if (mask != null && !mask[index]) continue;
                var px = transform.X((x - offset) / step) * step + offset;
                var py = transform.Y((y - offset) / step) * step + offset;
                // An unseen part of the detection zone cannot be judged empty.
                if ((px < 0 || py < 0 || px > width - 1 || py > height - 1) &&
                    x >= left && x < right && y >= top && y < bottom)
                {
                    clipped = true;
                    return null;
                }
                aligned[index] = Sample(current, width, height, Math.Clamp(px, 0, width - 1), Math.Clamp(py, 0, height - 1));
            }
        return aligned;
    }

    private static byte[] Downsample(byte[] frame, int width, int height, int step)
    {
        if (step == 1) return frame;
        var small = new byte[width / step * (height / step)];
        for (var y = 0; y < height; y += step)
            for (var x = 0; x < width; x += step)
            {
                var sum = 0;
                for (var dy = 0; dy < step; dy++)
                    for (var dx = 0; dx < step; dx++)
                        sum += frame[(y + dy) * width + x + dx];
                small[y / step * (width / step) + x / step] = (byte)(sum / (step * step));
            }
        return small;
    }

    private static List<Match> FindMatches(byte[] reference, byte[] current, int width, int step,
        int left, int top, int right, int bottom, bool[]? mask)
    {
        const int columns = 6, rows = 5, w = PlateComparison.Width, h = PlateComparison.Height;
        const int stride = SearchX * 2 + 1;
        var scores = new double[stride * (SearchY * 2 + 1)];
        var matches = new List<Match>();
        for (var row = 0; row < rows; row++)
            for (var col = 0; col < columns; col++)
            {
                var x0 = Math.Max(Radius, (left + (right - left) * col / columns) / step);
                var x1 = Math.Min(w - Radius, (left + (right - left) * (col + 1) / columns) / step);
                var y0 = Math.Max(Radius, (top + (bottom - top) * row / rows) / step);
                var y1 = Math.Min(h - Radius, (top + (bottom - top) * (row + 1) / rows) / step);
                var bestCorner = 20;
                var anchorX = -1;
                var anchorY = -1;
                for (var y = y0; y < y1; y++)
                    for (var x = x0; x < x1; x++)
                    {
                        if (mask != null && !mask[(y * step + step / 2) * width + x * step + step / 2]) continue;
                        var index = y * w + x;
                        var corner = Math.Min(Math.Abs(reference[index + 1] - reference[index - 1]),
                            Math.Abs(reference[index + w] - reference[index - w]));
                        if (corner <= bestCorner) continue;
                        bestCorner = corner;
                        anchorX = x;
                        anchorY = y;
                    }
                if (anchorX < 0) continue;

                Array.Fill(scores, -1.0);
                var best = -1.0;
                var matchX = 0;
                var matchY = 0;
                for (var dy = -SearchY; dy <= SearchY; dy++)
                    for (var dx = -SearchX; dx <= SearchX; dx++)
                    {
                        var x = anchorX + dx;
                        var y = anchorY + dy;
                        if (x < Radius || x >= w - Radius || y < Radius || y >= h - Radius) continue;
                        var score = Correlation(reference, current, anchorX, anchorY, x, y);
                        scores[(dy + SearchY) * stride + dx + SearchX] = score;
                        if (score <= best) continue;
                        best = score;
                        matchX = x;
                        matchY = y;
                    }
                if (best < 0.90) continue;

                var unique = true;
                for (var i = 0; i < scores.Length; i++)
                {
                    if (scores[i] < best - 0.06) continue;
                    if (Math.Abs(anchorX + i % stride - SearchX - matchX) > 2 ||
                        Math.Abs(anchorY + i / stride - SearchY - matchY) > 2)
                    {
                        unique = false;
                        break;
                    }
                }
                if (unique) matches.Add(new(anchorX, anchorY, matchX, matchY));
            }
        return matches;
    }

    private static double Correlation(byte[] a, byte[] b, int ax, int ay, int bx, int by)
    {
        const int w = PlateComparison.Width, n = (Radius * 2 + 1) * (Radius * 2 + 1);
        int sumA = 0, sumB = 0, aa = 0, bb = 0, ab = 0;
        for (var y = -Radius; y <= Radius; y++)
            for (var x = -Radius; x <= Radius; x++)
            {
                var av = a[(ay + y) * w + ax + x];
                var bv = b[(by + y) * w + bx + x];
                sumA += av;
                sumB += bv;
                aa += av * av;
                bb += bv * bv;
                ab += av * bv;
            }
        var varianceA = n * aa - sumA * sumA;
        var varianceB = n * bb - sumB * sumB;
        return varianceA == 0 || varianceB == 0 ? -1 :
            (n * ab - sumA * sumB) / Math.Sqrt((double)varianceA * varianceB);
    }

    private static Transform? Fit(List<Match> matches, int zoneWidth, int zoneHeight)
    {
        const double tolerance = 1.2;
        var best = new List<Match>();
        for (var i = 0; i < matches.Count; i++)
            for (var j = 0; j < i; j++)
            {
                var a = matches[i];
                var b = matches[j];
                if (Math.Abs(a.X - b.X) < zoneWidth * 0.25 || Math.Abs(a.Y - b.Y) < zoneHeight * 0.25) continue;
                var sx = (a.CurrentX - b.CurrentX) / (double)(a.X - b.X);
                var sy = (a.CurrentY - b.CurrentY) / (double)(a.Y - b.Y);
                if (sx is < MinScale or > MaxScale || sy is < MinScale or > MaxScale) continue;
                var transform = new Transform(sx, sy, a.CurrentX - sx * a.X, a.CurrentY - sy * a.Y);
                var inliers = matches.Where(m => Math.Abs(transform.X(m.X) - m.CurrentX) <= tolerance &&
                    Math.Abs(transform.Y(m.Y) - m.CurrentY) <= tolerance).ToList();
                if (inliers.Count > best.Count) best = inliers;
            }

        if (best.Count < 6 || best.Count < matches.Count * 0.75 ||
            best.Max(m => m.X) - best.Min(m => m.X) < zoneWidth * 0.45 ||
            best.Max(m => m.Y) - best.Min(m => m.Y) < zoneHeight * 0.45)
            return null;

        var (scaleX, offsetX) = Regression(best.Select(m => (m.X, m.CurrentX)));
        var (scaleY, offsetY) = Regression(best.Select(m => (m.Y, m.CurrentY)));
        return scaleX is < MinScale or > MaxScale || scaleY is < MinScale or > MaxScale
            ? null : new(scaleX, scaleY, offsetX, offsetY);
    }

    private static (double Scale, double Offset) Regression(IEnumerable<(int Reference, int Current)> points)
    {
        var data = points.ToArray();
        var x = data.Average(p => p.Reference);
        var y = data.Average(p => p.Current);
        var scale = data.Sum(p => (p.Reference - x) * (p.Current - y)) / data.Sum(p => Math.Pow(p.Reference - x, 2));
        return (scale, y - x * scale);
    }

    private static byte Sample(byte[] frame, int width, int height, double x, double y)
    {
        var x0 = (int)x;
        var y0 = (int)y;
        var x1 = Math.Min(x0 + 1, width - 1);
        var y1 = Math.Min(y0 + 1, height - 1);
        var fx = x - x0;
        var fy = y - y0;
        var a = frame[y0 * width + x0] * (1 - fx) + frame[y0 * width + x1] * fx;
        var b = frame[y1 * width + x0] * (1 - fx) + frame[y1 * width + x1] * fx;
        return (byte)Math.Round(a * (1 - fy) + b * fy);
    }
}
