using System.Globalization;
using System.Text.RegularExpressions;

namespace Kobracharmer;

/// <summary>One object on the plate: the slicer's name for it, and its outline seen from above ([x, y] in mm).</summary>
public record GcodeObject(string Name, IReadOnlyList<float[]> Outline)
{
    /// <summary>"cube.stl_id_0_copy_1" is a name for the printer; people know it as "cube".</summary>
    public string Label => Suffix.Replace(Name, "${part}") is { Length: > 0 } label ? label.Replace('_', ' ') : Name;

    private static readonly Regex Suffix = new(@"(\.(stl|step|stp|3mf|obj|drc|amf))?(?<part>-[^/]*?)?_id_\d+_copy_\d+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}

/// <summary>
/// Reads the objects that OrcaSlicer and Slicer Next name before the first layer:
/// EXCLUDE_OBJECT_DEFINE NAME=cube.stl_id_0_copy_0 CENTER=175,175 POLYGON=[[165,165],[185,165],…]
/// </summary>
public static class GcodeObjects
{
    private const string Define = "EXCLUDE_OBJECT_DEFINE ";
    private const int MaxLines = 200_000;    // thumbnails come first, in lines of some 78 characters
    public const int MaxObjects = 500;

    public static IReadOnlyList<GcodeObject> Read(string path)
    {
        var objects = new List<GcodeObject>();
        using var reader = new StreamReader(path);
        for (var i = 0; i < MaxLines && objects.Count < MaxObjects && reader.ReadLine() is { } line; i++)
        {
            if (line.StartsWith(';') && GcodePreview.IsLayerMarker(line)) break;
            if (line.StartsWith(Define, StringComparison.Ordinal) && Parse(line) is { } item && objects.All(known => known.Name != item.Name))
                objects.Add(item);
        }
        return objects;
    }

    private static GcodeObject? Parse(string line)
    {
        string? name = null;
        var outline = new List<float[]>();
        foreach (var word in line[Define.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (word.StartsWith("NAME=", StringComparison.Ordinal)) name = word["NAME=".Length..];
            if (!word.StartsWith("POLYGON=", StringComparison.Ordinal)) continue;
            foreach (var point in word["POLYGON=".Length..].Split("],[", StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = point.Trim('[', ']').Split(',');
                if (parts.Length != 2 || !Number(parts[0], out var x) || !Number(parts[1], out var y)) return null;
                outline.Add([x, y]);
            }
        }
        return string.IsNullOrEmpty(name) || outline.Count < 3 ? null : new GcodeObject(name, outline);
    }

    private static bool Number(string text, out float value) =>
        float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && float.IsFinite(value);

    /// <summary>How far the objects stay from the edge of the bed, in mm; below zero is outside it. Null when unknown.</summary>
    public static double? EdgeDistance(IReadOnlyList<GcodeObject> objects, PrintBed? bed)
    {
        if (bed == null || objects.Count == 0) return null;
        return Math.Round(objects.SelectMany(item => item.Outline).Min(point =>
            Math.Min(Math.Min(point[0] - bed.MinX, bed.MaxX - point[0]), Math.Min(point[1] - bed.MinY, bed.MaxY - point[1]))), 1);
    }
}
