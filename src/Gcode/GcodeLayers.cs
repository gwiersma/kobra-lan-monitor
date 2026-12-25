using System.Buffers.Binary;
using System.Text.Json;

namespace Kobracharmer;

/// <summary>One layer in the index: its height, how many segments it has, and where they are.</summary>
public record LayerInfo(float Z, int Segments, long Offset);

public record LayerBounds(float MinX, float MaxX, float MinY, float MaxY, float MinZ, float MaxZ);

/// <summary>The printer's bed as the slicer wrote it, in the same millimetres as the moves.</summary>
public record PrintBed(float MinX, float MaxX, float MinY, float MaxY);

/// <summary>The layer index of a job's G-code (#60). Bed is null when the G-code doesn't say.</summary>
public record LayerIndex(int Version, LayerBounds Bounds, IReadOnlyList<LayerInfo> Layers, PrintBed? Bed = null);

/// <summary>
/// Splits G-code into layers of simplified extrusion segments for the layer viewer (#60), so the
/// browser never loads the raw file. Parsing is GcodePreview.Walk's, so the thumbnail and the viewer
/// agree. A layer starts at a layer marker, or at a new height in G-code without markers.
///
/// The moves are stored as little-endian float32 [x0, y0, x1, y1] per segment, layer after layer;
/// the index (JSON) holds each layer's height, segment count and byte offset. Simplification joins
/// segments of one continuous path that are nearly collinear (within <see cref="Tolerance"/> mm) or
/// shorter than <see cref="MinLength"/> mm.
/// </summary>
public static class GcodeLayers
{
    public const int FormatVersion = 2;
    public const double Tolerance = 0.02;
    public const double MinLength = 0.1;
    private const int SegmentBytes = 16;

    /// <summary>Writes the layer file and returns its index.</summary>
    public static LayerIndex Build(string gcodePath, string layersPath)
    {
        var layers = new List<LayerInfo>();
        float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
        float minZ = float.MaxValue, maxZ = float.MinValue;
        var temporary = layersPath + ".tmp";
        using (var output = new BufferedStream(File.Create(temporary), 1 << 16))
        {
            var sawMarker = false;
            var open = false;           // a layer has started and has segments
            var layerZ = 0f;
            var segments = 0;
            long offset = 0, layerOffset = 0;
            // The path being simplified: anchor A (already emitted up to here) and pending point B.
            (double X, double Y)? anchor = null, pending = null;
            var buffer = new byte[SegmentBytes];

            void Emit((double X, double Y) from, (double X, double Y) to)
            {
                BinaryPrimitives.WriteSingleLittleEndian(buffer, (float)from.X);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(4), (float)from.Y);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(8), (float)to.X);
                BinaryPrimitives.WriteSingleLittleEndian(buffer.AsSpan(12), (float)to.Y);
                output.Write(buffer);
                offset += SegmentBytes;
                segments++;
                minX = Math.Min(minX, (float)Math.Min(from.X, to.X)); maxX = Math.Max(maxX, (float)Math.Max(from.X, to.X));
                minY = Math.Min(minY, (float)Math.Min(from.Y, to.Y)); maxY = Math.Max(maxY, (float)Math.Max(from.Y, to.Y));
            }

            void FlushPath()
            {
                if (anchor is { } a && pending is { } b) Emit(a, b);
                anchor = pending = null;
            }

            void CloseLayer()
            {
                FlushPath();
                if (open && segments > 0)
                {
                    layers.Add(new LayerInfo(layerZ, segments, layerOffset));
                    minZ = Math.Min(minZ, layerZ);
                    maxZ = Math.Max(maxZ, layerZ);
                }
                open = false;
                segments = 0;
                layerOffset = offset;
            }

            GcodePreview.Walk(gcodePath, (from, to, _) =>
            {
                if (open && !sawMarker && Math.Abs(to.Z - layerZ) > 1e-4) CloseLayer();
                if (!open)
                {
                    open = true;
                    layerZ = (float)to.Z;
                    layerOffset = offset;
                }
                layerZ = Math.Max(layerZ, (float)to.Z);
                (double X, double Y) start = (from.X, from.Y), end = (to.X, to.Y);
                if (pending is not { } b || Math.Abs(b.X - start.X) > 1e-6 || Math.Abs(b.Y - start.Y) > 1e-6)
                {
                    // Not a continuation of the current path: finish it and start a new one.
                    FlushPath();
                    anchor = start;
                    pending = end;
                    return;
                }
                var a = anchor!.Value;
                var forward = (b.X - a.X) * (end.X - b.X) + (b.Y - a.Y) * (end.Y - b.Y) > 0;
                if (Length(a, b) < MinLength || forward && Distance(b, a, end) < Tolerance)
                {
                    pending = end;      // B adds nothing visible: go straight from A to the new end
                    return;
                }
                Emit(a, b);
                anchor = b;
                pending = end;
            }, () =>
            {
                sawMarker = true;
                CloseLayer();
            });
            CloseLayer();
        }
        File.Move(temporary, layersPath, overwrite: true);
        var bounds = layers.Count == 0 ? new LayerBounds(0, 0, 0, 0, 0, 0) : new LayerBounds(minX, maxX, minY, maxY, minZ, maxZ);
        return new LayerIndex(FormatVersion, bounds, layers, GcodeMetadataReader.ReadBed(gcodePath));
    }

    /// <summary>The cached index, or null when it's missing or from an older format.</summary>
    public static LayerIndex? ReadIndex(string indexPath, string layersPath)
    {
        if (!File.Exists(indexPath) || !File.Exists(layersPath)) return null;
        try
        {
            var index = JsonSerializer.Deserialize<LayerIndex>(File.ReadAllBytes(indexPath));
            return index?.Version == FormatVersion ? index : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static void WriteIndex(string indexPath, LayerIndex index)
    {
        var temporary = indexPath + ".tmp";
        File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(index));
        File.Move(temporary, indexPath, overwrite: true);
    }

    /// <summary>
    /// Copies layers to <paramref name="destination"/>: for each, its number and segment count
    /// (uint32 LE each), then its floats. Stops before going over <paramref name="maxBytes"/>, except
    /// that the first layer is always sent. Returns how many layers were written.
    /// </summary>
    public static async Task<int> CopyLayersAsync(string layersPath, LayerIndex index, IEnumerable<int> numbers,
        Stream destination, long maxBytes, CancellationToken ct)
    {
        await using var source = new FileStream(layersPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        var header = new byte[8];
        long written = 0;
        var count = 0;
        foreach (var number in numbers)
        {
            if (number < 0 || number >= index.Layers.Count) continue;
            var layer = index.Layers[number];
            var bytes = (long)layer.Segments * SegmentBytes;
            if (count > 0 && written + bytes + header.Length > maxBytes) break;
            BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)number);
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), (uint)layer.Segments);
            await destination.WriteAsync(header, ct);
            source.Position = layer.Offset;
            var remaining = bytes;
            var chunk = new byte[(int)Math.Min(1 << 16, Math.Max(bytes, 1))];
            while (remaining > 0)
            {
                var read = await source.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, remaining)), ct);
                if (read == 0) throw new EndOfStreamException("The layer file is shorter than its index.");
                await destination.WriteAsync(chunk.AsMemory(0, read), ct);
                remaining -= read;
            }
            written += bytes + header.Length;
            count++;
        }
        return count;
    }

    private static double Length((double X, double Y) a, (double X, double Y) b) => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    /// <summary>Distance of point p from the line through a and b (or from a, when they coincide).</summary>
    private static double Distance((double X, double Y) p, (double X, double Y) a, (double X, double Y) b)
    {
        var length = Length(a, b);
        if (length < 1e-9) return Length(a, p);
        return Math.Abs((b.X - a.X) * (a.Y - p.Y) - (a.X - p.X) * (b.Y - a.Y)) / length;
    }
}
