namespace KobraLanMonitor;

public readonly record struct PlateZonePoint(double X, double Y);

internal static class PlateZone
{
    public const int MaxPoints = 16;
    private const double MinArea = 0.0025;

    public static bool IsValid(PlateZonePoint[] points)
    {
        if (points.Length is < 3 or > MaxPoints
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
