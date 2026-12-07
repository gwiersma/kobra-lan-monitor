using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace KobraLanMonitor;

/// <summary>
/// Adds a rendered thumbnail to G-code that has none (#56), for the printer's screen. The Orca-based
/// command lines ask for "; thumbnails = 230x110/PNG" but write no image (they have no OpenGL).
///
/// The block goes where the Orca-based slicers put it, straight after "; HEADER_BLOCK_END":
/// <code>
/// ; THUMBNAIL_BLOCK_START
/// ; thumbnail begin 230x110 &lt;base64 length&gt;
/// ; &lt;base64, at most 78 characters a line&gt;
/// ; thumbnail end
/// ; THUMBNAIL_BLOCK_END
/// </code>
/// The stored file is never changed: <see cref="OpenForUpload"/> returns a stream of the original
/// bytes with the block spliced in.
/// </summary>
public static partial class GcodeThumbnails
{
    private const int TailBytes = 512 * 1024;   // the config block with "; thumbnails = …" is at the end
    private static readonly (int Width, int Height) DefaultSize = (230, 110);   // Kobra 3 / Kobra 3 Max

    /// <summary>
    /// The G-code to upload: the file as stored, or (when it has no thumbnail and one can be
    /// rendered) with a thumbnail block added. Returns the stream and its length.
    /// </summary>
    public static (Stream Content, long Length) OpenForUpload(string path, GcodeMetadata? metadata)
    {
        var file = File.OpenRead(path);
        if (metadata?.ThumbnailContentType != null) return (file, file.Length);
        try
        {
            var block = Block(path, metadata?.FilamentColours, file);
            if (block == null)
            {
                file.Position = 0;
                return (file, file.Length);
            }
            var insertAt = InsertOffset(file);
            file.Position = 0;
            var content = new SplicedStream(file, insertAt, block);
            return (content, content.Length);
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <summary>The thumbnail block, or null when the G-code has nothing to draw or wants no PNG.</summary>
    internal static byte[]? Block(string path, IReadOnlyList<string>? colours, Stream file)
    {
        var sizes = RequestedSizes(file);
        if (sizes.Count == 0) return null;
        var text = new StringBuilder("; THUMBNAIL_BLOCK_START\n");
        foreach (var (width, height) in sizes)
        {
            if (GcodePreview.Render(path, colours, width, height) is not { } png) return null;
            var base64 = Convert.ToBase64String(png);
            text.Append(CultureInfo.InvariantCulture, $"; thumbnail begin {width}x{height} {base64.Length}\n");
            for (var i = 0; i < base64.Length; i += 78)
                text.Append("; ").Append(base64.AsSpan(i, Math.Min(78, base64.Length - i))).Append('\n');
            text.Append("; thumbnail end\n");
        }
        text.Append("; THUMBNAIL_BLOCK_END\n\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    /// <summary>
    /// The PNG sizes from "; thumbnails = 230x110/PNG, 96x96/PNG" in the config block. JPG and QOI
    /// entries are skipped (only PNG is rendered); without the setting, the Kobra 3 size.
    /// </summary>
    internal static IReadOnlyList<(int Width, int Height)> RequestedSizes(Stream file)
    {
        var start = Math.Max(0, file.Length - TailBytes);
        file.Position = start;
        var buffer = new byte[file.Length - start];
        file.ReadExactly(buffer);
        string? setting = null;
        string format = "PNG";
        foreach (var line in Encoding.UTF8.GetString(buffer).Split('\n'))
        {
            var match = Setting().Match(line);
            if (!match.Success) continue;
            if (match.Groups[1].Value == "thumbnails") setting = match.Groups[2].Value.Trim();
            else format = match.Groups[2].Value.Trim().ToUpperInvariant();
        }
        if (setting == null) return [DefaultSize];

        var sizes = new List<(int, int)>();
        foreach (var entry in setting.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var size = Size().Match(entry);
            if (!size.Success) continue;
            var entryFormat = size.Groups[3].Success ? size.Groups[3].Value.ToUpperInvariant() : format;
            if (entryFormat != "PNG") continue;
            int width = int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture), height = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
            if (width is > 0 and <= 1024 && height is > 0 and <= 1024) sizes.Add((width, height));
        }
        return sizes;
    }

    /// <summary>The byte offset just after the "; HEADER_BLOCK_END" line and the blank line after it, or 0.</summary>
    internal static long InsertOffset(Stream file)
    {
        file.Position = 0;
        var buffer = new byte[(int)Math.Min(GcodeMetadataReader.HeadBytes, file.Length)];
        file.ReadExactly(buffer);
        var marker = "; HEADER_BLOCK_END"u8;
        var index = buffer.AsSpan().IndexOf(marker);
        if (index < 0) return 0;
        var end = buffer.AsSpan(index).IndexOf((byte)'\n');
        if (end < 0) return 0;
        var offset = index + end + 1;
        if (offset < buffer.Length && buffer[offset] == '\n') offset++;   // keep the blank line before the block
        else if (offset + 1 < buffer.Length && buffer[offset] == '\r' && buffer[offset + 1] == '\n') offset += 2;
        return offset;
    }

    [GeneratedRegex(@"^;\s*(thumbnails|thumbnails_format)\s*=\s*(.*)$")]
    private static partial Regex Setting();

    [GeneratedRegex(@"^(\d+)x(\d+)(?:/([A-Za-z]+))?", RegexOptions.IgnoreCase)]
    private static partial Regex Size();

    /// <summary>A read-only stream: the inner stream with extra bytes inserted at an offset.</summary>
    private sealed class SplicedStream(Stream inner, long insertAt, byte[] insert) : Stream
    {
        private long _position;

        public override bool CanRead => true;
        // Seekable so HttpClient sends a Content-Length instead of a chunked body.
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length { get; } = inner.Length + insert.Length;
        public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int read;
            if (_position >= Length) return 0;
            if (_position < insertAt)
            {
                read = inner.Read(buffer[..(int)Math.Min(buffer.Length, insertAt - _position)]);
            }
            else if (_position < insertAt + insert.Length)
            {
                var from = (int)(_position - insertAt);
                read = Math.Min(buffer.Length, insert.Length - from);
                insert.AsSpan(from, read).CopyTo(buffer);
            }
            else
            {
                read = inner.Read(buffer);
            }
            _position += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                _ => Length + offset,
            };
            ArgumentOutOfRangeException.ThrowIfNegative(target);
            _position = target;
            inner.Position = target < insertAt ? target : Math.Max(insertAt, target - insert.Length);
            return _position;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
