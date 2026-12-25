using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;

namespace Kobracharmer;

/// <summary>
/// Renders a thumbnail from the extrusion moves in G-code (#26), for files without an embedded
/// thumbnail. the slicer sidecar's command line (OrcaSlicer) has no OpenGL, so its G-code never has one.
///
/// The view is isometric from the front left, with a depth buffer, coloured by active tool
/// and shaded by height. Moves before the first layer marker (purge lines from the start
/// G-code) are left out when the file has layer markers. No dependencies: the PNG is written here.
/// </summary>
public static class GcodePreview
{
    public const int Size = 300;
    private const int Margin = 8;

    // Camera direction (towards the viewer) and the screen axes that go with it.
    private static readonly (double X, double Y, double Z) Toward = Normalize(-1, -1, 1.1);
    private static readonly (double X, double Y, double Z) Right = Normalize(1, -1, 0);
    private static readonly (double X, double Y, double Z) Up = Cross(Toward, Right);

    /// <summary>A PNG of the print, or null when the G-code has no extrusion moves.</summary>
    public static byte[]? Render(string path, IReadOnlyList<string>? colours = null) => Render(path, colours, Size, Size);

    /// <summary>A PNG of the given size (the printer's screen asks for e.g. 230x110, #56).</summary>
    public static byte[]? Render(string path, IReadOnlyList<string>? colours, int width, int height)
    {
        // Pass 1: the screen bounds of everything that's drawn.
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        double minZ = double.MaxValue, maxZ = double.MinValue;
        var count = 0;
        Walk(path, (from, to, _) =>
        {
            foreach (var p in new[] { from, to })
            {
                var (sx, sy) = (Dot(p, Right), -Dot(p, Up));
                minX = Math.Min(minX, sx); maxX = Math.Max(maxX, sx);
                minY = Math.Min(minY, sy); maxY = Math.Max(maxY, sy);
                minZ = Math.Min(minZ, p.Z); maxZ = Math.Max(maxZ, p.Z);
            }
            count++;
        });
        if (count == 0) return null;

        var scale = Math.Min((width - 2 * Margin) / Math.Max(maxX - minX, 0.001), (height - 2 * Margin) / Math.Max(maxY - minY, 0.001));
        var offsetX = (width - (maxX - minX) * scale) / 2 - minX * scale;
        var offsetY = (height - (maxY - minY) * scale) / 2 - minY * scale;
        var zRange = Math.Max(maxZ - minZ, 0.001);
        var palette = colours?.Select(ParseColour).ToArray() ?? [];
        var fallback = palette.FirstOrDefault() ?? (0x5B, 0x9B, 0xFF);
        var pixels = new byte[width * height * 4];
        var depth = new float[width * height];
        Array.Fill(depth, float.MinValue);
        // Thin lines leave gaps in small renders; a 2 px pen fills them.
        var pen = scale < 4 ? 2 : 1;

        // Pass 2: draw every extrusion as a line, nearest point wins.
        Walk(path, (from, to, tool) =>
        {
            var (red, green, blue) = tool < palette.Length ? palette[tool] ?? fallback : fallback;
            double x0 = Dot(from, Right) * scale + offsetX, y0 = -Dot(from, Up) * scale + offsetY;
            double x1 = Dot(to, Right) * scale + offsetX, y1 = -Dot(to, Up) * scale + offsetY;
            double d0 = Dot(from, Toward), d1 = Dot(to, Toward);
            var steps = Math.Max(1, (int)Math.Ceiling(Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))));
            var shade = 0.45 + 0.55 * ((from.Z + to.Z) / 2 - minZ) / zRange;
            // Lines running towards the viewer catch less light, which brings out the layer texture.
            var length = Math.Max(Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2)), 1e-9);
            shade *= 0.85 + 0.15 * Math.Abs((to.X - from.X) / length);
            for (var step = 0; step <= steps; step++)
            {
                var t = (double)step / steps;
                var px = (int)(x0 + (x1 - x0) * t);
                var py = (int)(y0 + (y1 - y0) * t);
                var d = (float)(d0 + (d1 - d0) * t);
                for (var dy = 0; dy < pen; dy++)
                for (var dx = 0; dx < pen; dx++)
                {
                    int x = px + dx, y = py + dy;
                    if (x < 0 || y < 0 || x >= width || y >= height) continue;
                    var index = y * width + x;
                    if (d < depth[index]) continue;
                    depth[index] = d;
                    pixels[index * 4] = (byte)Math.Min(255, red * shade);
                    pixels[index * 4 + 1] = (byte)Math.Min(255, green * shade);
                    pixels[index * 4 + 2] = (byte)Math.Min(255, blue * shade);
                    pixels[index * 4 + 3] = 255;
                }
            }
        });
        return EncodePng(pixels, width, height);
    }

    internal readonly record struct Point(double X, double Y, double Z);

    /// <summary>
    /// Calls draw for every extruding XY move (G0/G1; arcs as straight lines), and layer for every
    /// layer marker once printing has started. Shared by the thumbnail and the layer viewer (#60).
    /// </summary>
    internal static void Walk(string path, Action<Point, Point, int> draw, Action? layer = null)
    {
        var hasLayers = HasLayerMarkers(path);
        var printing = !hasLayers;
        var custom = false;
        double x = 0, y = 0, z = 0, e = 0;
        var tool = 0;
        bool absolute = true, absoluteE = true;
        using var reader = new StreamReader(path, System.Text.Encoding.UTF8, true, 1 << 16);
        while (reader.ReadLine() is { } raw)
        {
            var line = raw.AsSpan().TrimStart();
            if (line.IsEmpty) continue;
            if (line[0] == ';')
            {
                if (hasLayers && IsLayerMarker(line))
                {
                    printing = true;
                    layer?.Invoke();
                }
                else if (Feature(line) is { IsEmpty: false } feature)
                    custom = feature.Equals("Custom", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            var comment = line.IndexOf(';');
            if (comment >= 0) line = line[..comment];
            var command = NextWord(ref line);
            switch (command)
            {
                case "G90": absolute = true; absoluteE = true; continue;
                case "G91": absolute = false; absoluteE = false; continue;
                case "M82": absoluteE = true; continue;
                case "M83": absoluteE = false; continue;
                case "G92":
                    while (NextWord(ref line) is { Length: > 1 } word)
                        if (word[0] is 'E' or 'e' && TryNumber(word[1..], out var value)) e = value;
                    continue;
                case "G0" or "G1" or "G2" or "G3" or "G00" or "G01" or "G02" or "G03":
                    break;
                default:
                    if (command.Length > 1 && command[0] is 'T' or 't'
                        && int.TryParse(command[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var selectedTool))
                        tool = selectedTool;
                    continue;
            }

            double nx = x, ny = y, nz = z, extruded = 0;
            bool moved = false;
            while (NextWord(ref line) is { Length: > 1 } word)
            {
                if (!TryNumber(word[1..], out var value)) continue;
                switch (word[0])
                {
                    case 'X' or 'x': nx = absolute ? value : x + value; moved = true; break;
                    case 'Y' or 'y': ny = absolute ? value : y + value; moved = true; break;
                    case 'Z' or 'z': nz = absolute ? value : z + value; break;
                    case 'E' or 'e':
                        extruded = absoluteE ? value - e : value;
                        e = absoluteE ? value : e + value;
                        break;
                }
            }
            if (printing && !custom && moved && extruded > 0 && command is not ("G0" or "G00"))
                draw(new Point(x, y, z), new Point(nx, ny, nz), tool);
            (x, y, z) = (nx, ny, nz);
        }
    }

    // ";TYPE:Outer wall" or "; FEATURE: Outer wall". "Custom" is the printer profile's own G-code. On an S1 Max
    // that is a purge line behind the bed (Y352), inside the first layer (#179): not part of the print.
    private static ReadOnlySpan<char> Feature(ReadOnlySpan<char> line)
    {
        var text = line.TrimStart(';').TrimStart();
        return text.StartsWith("TYPE:", StringComparison.OrdinalIgnoreCase) ? text["TYPE:".Length..].Trim()
            : text.StartsWith("FEATURE:", StringComparison.OrdinalIgnoreCase) ? text["FEATURE:".Length..].Trim() : [];
    }

    private static bool HasLayerMarkers(string path)
    {
        using var reader = new StreamReader(path, System.Text.Encoding.UTF8, true, 1 << 16);
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(';') && IsLayerMarker(line.AsSpan())) return true;
        return false;
    }

    // ";LAYER_CHANGE" (Orca/Slicer Next/Prusa), "; CHANGE_LAYER" (Orca), ";LAYER:0" (Cura).
    internal static bool IsLayerMarker(ReadOnlySpan<char> line)
    {
        var text = line.TrimStart(';').TrimStart();
        return text.StartsWith("LAYER_CHANGE", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("CHANGE_LAYER", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("LAYER:", StringComparison.OrdinalIgnoreCase);
    }

    private static ReadOnlySpan<char> NextWord(ref ReadOnlySpan<char> line)
    {
        line = line.TrimStart();
        var end = line.IndexOfAny(' ', '\t');
        var word = end < 0 ? line : line[..end];
        line = end < 0 ? [] : line[end..];
        return word;
    }

    private static bool TryNumber(ReadOnlySpan<char> text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    private static (int, int, int)? ParseColour(string? colour)
    {
        var hex = colour?.Trim().Trim('"').TrimStart('#');
        if (hex is not { Length: >= 6 } || !int.TryParse(hex[..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return null;
        var (r, g, b) = ((rgb >> 16) & 0xFF, (rgb >> 8) & 0xFF, rgb & 0xFF);
        // Very dark filament would disappear in the shading; lift it a little.
        var lift = Math.Max(0, 90 - Math.Max(r, Math.Max(g, b)));
        return (r + lift, g + lift, b + lift);
    }

    private static (double X, double Y, double Z) Normalize(double x, double y, double z)
    {
        var length = Math.Sqrt(x * x + y * y + z * z);
        return (x / length, y / length, z / length);
    }

    private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b) =>
        Normalize(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    private static double Dot(Point p, (double X, double Y, double Z) axis) => p.X * axis.X + p.Y * axis.Y + p.Z * axis.Z;

    /// <summary>An RGBA PNG (8 bits per channel, no filtering).</summary>
    internal static byte[] EncodePng(byte[] rgba, int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // bit depth
        header[9] = 6;  // RGBA
        WriteChunk(output, "IHDR", header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (var row = 0; row < height; row++)
            {
                zlib.WriteByte(0);
                zlib.Write(rgba, row * width * 4, width * 4);
            }
        }
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(number, data.Length);
        output.Write(number);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32(typeBytes, data));
        output.Write(number);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in type) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFF;
    }
}
