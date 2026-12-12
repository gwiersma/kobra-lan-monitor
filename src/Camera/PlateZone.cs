namespace KobraLanMonitor;

public readonly record struct PlateZonePoint(double X, double Y);

internal static class PlateZone
{
    public const int MaxPoints = 16;
    private const double MinArea = 0.0025;

    /// <summary>Corners a zone may get by clipping it to the picture, besides the ones drawn.</summary>
    public const int ClipPoints = 4;

    public static bool IsValid(PlateZonePoint[] points, int maxPoints = MaxPoints)
    {
        if (points.Length < 3 || points.Length > maxPoints
            || points.Any(p => !double.IsFinite(p.X) || !double.IsFinite(p.Y) || p.X is < 0 or > 1 || p.Y is < 0 or > 1)
            || points.Distinct().Count() != points.Length)
            return false;

        var twiceArea = 0.0;
        for (var i = 0; i < points.Length; i++)
        {
            var next = (i + 1) % points.Length;
            var a = points[i];
            var b = points[next];
            twiceArea += a.X * b.Y - b.X * a.Y;

            for (var j = i + 2; j < points.Length; j++)
            {
                var end = (j + 1) % points.Length;
                if (end != i && Intersects(a, b, points[j], points[end])) return false;
            }
        }
        return Math.Abs(twiceArea) >= 2 * MinArea;
    }

    /// <summary>The pixel bounds of the zone in a width x height picture, and which pixels are inside.</summary>
    public static (int Left, int Top, int Right, int Bottom, bool[] Mask) Mask(PlateZonePoint[] zone, int width, int height)
    {
        var left = Math.Clamp((int)(zone.Min(p => p.X) * width), 0, width);
        var top = Math.Clamp((int)(zone.Min(p => p.Y) * height), 0, height);
        var right = Math.Clamp((int)Math.Ceiling(zone.Max(p => p.X) * width), left, width);
        var bottom = Math.Clamp((int)Math.Ceiling(zone.Max(p => p.Y) * height), top, height);
        var mask = new bool[width * height];
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
                mask[y * width + x] = Contains(zone, (x + 0.5) / width, (y + 0.5) / height);
        return (left, top, right, bottom, mask);
    }

    /// <summary>The zone shrunk towards its centre by this fraction.</summary>
    public static PlateZonePoint[] Shrink(PlateZonePoint[] zone, double fraction)
    {
        var (cx, cy) = (zone.Average(p => p.X), zone.Average(p => p.Y));
        return [.. zone.Select(p => new PlateZonePoint(cx + (p.X - cx) * (1 - fraction), cy + (p.Y - cy) * (1 - fraction)))];
    }

    /// <summary>The part of the zone inside the picture (0..1 both ways); empty when none is.
    /// Sutherland-Hodgman against each side, then without corners that coincide.</summary>
    public static PlateZonePoint[] Clip(PlateZonePoint[] zone)
    {
        var points = zone.ToList();
        foreach (var (inside, cross) in new (Func<PlateZonePoint, bool>, Func<PlateZonePoint, PlateZonePoint, PlateZonePoint>)[]
        {
            (p => p.X >= 0, (a, b) => At(a, b, (0 - a.X) / (b.X - a.X))),
            (p => p.X <= 1, (a, b) => At(a, b, (1 - a.X) / (b.X - a.X))),
            (p => p.Y >= 0, (a, b) => At(a, b, (0 - a.Y) / (b.Y - a.Y))),
            (p => p.Y <= 1, (a, b) => At(a, b, (1 - a.Y) / (b.Y - a.Y))),
        })
        {
            var input = points;
            points = [];
            for (var i = 0; i < input.Count; i++)
            {
                var current = input[i];
                var previous = input[(i + input.Count - 1) % input.Count];
                if (inside(current))
                {
                    if (!inside(previous)) points.Add(cross(previous, current));
                    points.Add(current);
                }
                else if (inside(previous)) points.Add(cross(previous, current));
            }
            if (points.Count == 0) return [];
        }
        var result = new List<PlateZonePoint>();
        foreach (var p in points.Select(p => new PlateZonePoint(Math.Clamp(Math.Round(p.X, 5), 0, 1), Math.Clamp(Math.Round(p.Y, 5), 0, 1))))
            if (result.Count == 0 || result[^1] != p) result.Add(p);
        while (result.Count > 1 && result[0] == result[^1]) result.RemoveAt(result.Count - 1);
        return [.. result.Distinct()];
    }

    private static PlateZonePoint At(PlateZonePoint a, PlateZonePoint b, double t) =>
        new(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t);

    public static bool Contains(PlateZonePoint[] points, double x, double y)
    {
        var inside = false;
        for (int i = 0, j = points.Length - 1; i < points.Length; j = i++)
        {
            var a = points[j];
            var b = points[i];
            if ((a.Y > y) != (b.Y > y) && x < (b.X - a.X) * (y - a.Y) / (b.Y - a.Y) + a.X)
                inside = !inside;
        }
        return inside;
    }

    private static double Cross(PlateZonePoint a, PlateZonePoint b, PlateZonePoint c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static bool Intersects(PlateZonePoint a, PlateZonePoint b, PlateZonePoint c, PlateZonePoint d)
    {
        if (Math.Max(a.X, b.X) < Math.Min(c.X, d.X) || Math.Max(c.X, d.X) < Math.Min(a.X, b.X)
            || Math.Max(a.Y, b.Y) < Math.Min(c.Y, d.Y) || Math.Max(c.Y, d.Y) < Math.Min(a.Y, b.Y))
            return false;
        return Cross(a, b, c) * Cross(a, b, d) <= 0 && Cross(c, d, a) * Cross(c, d, b) <= 0;
    }
}
