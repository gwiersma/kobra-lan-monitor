using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KobraLanMonitor;

internal sealed record ProjectPlate(int Number, string Name);
internal sealed record SliceProject(string? PrinterModel, ProjectPlate[] Plates);

internal static partial class SlicerArchive
{
    internal const int MaxPlates = 64;
    internal const long MaxGcodeBytes = 1024L * 1024 * 1024;
    private const int MaxSettingsBytes = 4 * 1024 * 1024;

    internal static bool IsSliced(string fileName) =>
        fileName.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase);

    internal static SliceProject ReadProject(Stream input)
    {
        using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
        using var settings = OpenSettings(archive, "Metadata/project_settings.config");
        using var config = JsonDocument.Parse(settings);
        if (config.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Invalid 3MF project settings.");
        var model = config.RootElement.TryGetProperty("printer_model", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

        using var layout = OpenSettings(archive, "Metadata/model_settings.config");
        using var reader = XmlReader.Create(layout, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxSettingsBytes,
        });
        var document = XDocument.Load(reader);
        var plates = (document.Root?.Elements("plate") ?? []).Select((plate, index) =>
        {
            // The CLI uses the order of the plates in model_settings.config.
            var name = plate.Elements("metadata").FirstOrDefault(element =>
                (string?)element.Attribute("key") == "plater_name")?.Attribute("value")?.Value;
            return new ProjectPlate(index + 1, string.IsNullOrWhiteSpace(name) ? $"Plate {index + 1}" : name);
        }).ToArray();

        if (plates.Length is 0 or > MaxPlates)
            throw new InvalidDataException($"A 3MF project must contain between 1 and {MaxPlates} plates.");
        return new SliceProject(model, plates);
    }

    private static Stream OpenSettings(ZipArchive archive, string name)
    {
        var entries = archive.Entries.Where(entry => entry.FullName == name).Take(2).ToArray();
        if (entries.Length != 1 || entries[0].Length is <= 0 or > MaxSettingsBytes)
            throw new InvalidDataException("Choose a 3MF project saved by OrcaSlicer or Anycubic Slicer Next, with project settings and plates.");
        var bytes = new byte[(int)entries[0].Length];
        using var entry = entries[0].Open();
        try { entry.ReadExactly(bytes); }
        catch (EndOfStreamException ex) { throw new InvalidDataException("A 3MF settings entry is incomplete.", ex); }
        if (entry.ReadByte() != -1) throw new InvalidDataException("Invalid 3MF settings entry length.");
        return new MemoryStream(bytes, writable: false);
    }

    internal static SortedDictionary<int, ZipArchiveEntry> ReadGcode(ZipArchive archive)
    {
        var plates = new SortedDictionary<int, ZipArchiveEntry>();
        long total = 0;
        foreach (var entry in archive.Entries)
        {
            var match = PlateGcode().Match(entry.FullName);
            if (!match.Success) continue;
            if (!int.TryParse(match.Groups[1].Value, out var number) || number is < 1 or > MaxPlates
                || entry.Length <= 0 || entry.Length > MaxGcodeBytes - total || !plates.TryAdd(number, entry))
                throw new InvalidDataException("Invalid, duplicate or oversized G-code plate in the 3MF archive.");
            total += entry.Length;
        }

        if (plates.Count == 0) throw new InvalidDataException("The 3MF archive contains no plate G-code.");
        return plates;
    }

    internal static string GcodeName(string fileName, int? plate = null)
    {
        var name = Path.GetFileName(fileName);
        var stem = IsSliced(name) ? name[..^".gcode.3mf".Length] : Path.GetFileNameWithoutExtension(name);
        return (plate is int number ? $"{stem} - Plate {number}" : stem) + ".gcode";
    }

    [GeneratedRegex(@"\AMetadata/plate_([0-9]+)\.gcode\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PlateGcode();
}
