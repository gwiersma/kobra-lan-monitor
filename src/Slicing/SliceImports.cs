using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kobracharmer;

/// <summary>What the slicer sidecar reports for an exported OrcaSlicer preset (POST /imports/check).</summary>
internal record ImportCheck(string Kind, string Name, string Base, string[] Compatible, string[] Ignored,
    string? LayerHeight = null, string? Type = null, string? Vendor = null, string? Model = null, string? Nozzle = null);

/// <summary>An imported OrcaSlicer printer, process or filament preset (#27), kept as exported but without the printer's address and key.</summary>
internal record ImportedProfile(Guid Id, string Kind, string Name, string Base, string[] Compatible,
    string? LayerHeight, string? Type, string? Vendor, DateTimeOffset Imported, JsonElement Profile, string? Model = null, string? Nozzle = null);

/// <summary>
/// Imported profiles in the data directory (slicer-imports/), so they survive app and sidecar updates.
/// The sidecar flattens them onto their Anycubic base profile at slice time.
/// </summary>
internal sealed class SliceImports(string dataDirectory)
{
    internal const int MaxFiles = 50;
    internal const int MaxImports = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.Combine(dataDirectory, "slicer-imports");
    private readonly Lock _lock = new();

    public IReadOnlyList<ImportedProfile> List()
    {
        lock (_lock)
        {
            if (!Directory.Exists(_directory)) return [];
            return Directory.EnumerateFiles(_directory, "*.json").Select(Read).OfType<ImportedProfile>()
                .OrderBy(item => item.Kind).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public ImportedProfile? Find(string kind, string name) =>
        List().FirstOrDefault(item => item.Kind == kind && item.Name == name);

    /// <summary>Saves a checked preset. An earlier import of the same kind and name is replaced.</summary>
    public ImportedProfile? Save(ImportCheck check, JsonElement profile)
    {
        lock (_lock)
        {
            var existing = List().FirstOrDefault(item => item.Kind == check.Kind && item.Name == check.Name);
            if (existing == null && List().Count >= MaxImports) return null;
            var saved = new ImportedProfile(existing?.Id ?? Guid.NewGuid(), check.Kind, check.Name, check.Base,
                check.Compatible, check.LayerHeight, check.Type, check.Vendor, DateTimeOffset.UtcNow, profile.Clone(), check.Model, check.Nozzle);
            Directory.CreateDirectory(_directory);
            var path = Path.Combine(_directory, $"{saved.Id:N}.json");
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(saved, JsonOptions));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return saved;
        }
    }

    public ImportedProfile? Delete(Guid id)
    {
        lock (_lock)
        {
            var path = Path.Combine(_directory, $"{id:N}.json");
            var item = Read(path);
            if (item != null) File.Delete(path);
            return item;
        }
    }

    private static ImportedProfile? Read(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<ImportedProfile>(File.ReadAllText(path), JsonOptions); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The preset as this app may check and keep it. An exported printer preset holds the printer's address, and the
    /// key or password to reach it: those are left out. A process or filament made for an imported printer preset
    /// also gets that preset's base, which is the name the slicer sidecar knows.
    /// </summary>
    public JsonElement Prepare(JsonElement profile)
    {
        if (JsonSerializer.SerializeToNode(profile) is not JsonObject copy) return profile;
        foreach (var key in copy.Select(item => item.Key).Where(key => key.StartsWith("print_host") || key.StartsWith("printhost_")).ToArray())
            copy.Remove(key);
        if (copy["compatible_printers"] is JsonArray printers)
        {
            var names = printers.Select(item => item is JsonValue value && value.TryGetValue(out string? name) ? name : null).ToArray();
            foreach (var printer in List().Where(item => item.Kind == "machine" && names.Contains(item.Name) && !names.Contains(item.Base)))
                printers.Add(printer.Base);
        }
        return JsonSerializer.SerializeToElement(copy);
    }

    /// <summary>
    /// The JSON presets in an upload: a single .json export, or a .zip (such as an OrcaSlicer preset
    /// bundle) with .json files. Entries over the size limit or with invalid JSON come back as errors.
    /// </summary>
    internal static List<(string File, JsonElement? Profile, string? Error)> ReadUpload(string fileName, Stream content)
    {
        var results = new List<(string, JsonElement?, string?)>();
        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            results.Add((fileName, Parse(content, out var error), error));
            return results;
        }

        using var archive = new ZipArchive(content, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            if (!entry.FullName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || entry.Name.Equals("bundle_structure.json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (results.Count == MaxFiles)
                throw new InvalidDataException($"The archive has more than {MaxFiles} profiles.");
            if (entry.Length > SlicerClient.MaxProfileBytes)
            {
                results.Add((entry.FullName, null, "The profile exceeds 256 KB."));
                continue;
            }
            using var stream = entry.Open();
            results.Add((entry.FullName, Parse(stream, out var error), error));
        }
        if (results.Count == 0) throw new InvalidDataException("The archive contains no .json profiles.");
        return results;
    }

    private static JsonElement? Parse(Stream stream, out string? error)
    {
        using var limited = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer)) > 0)
        {
            limited.Write(buffer, 0, read);
            if (limited.Length > SlicerClient.MaxProfileBytes)
            {
                error = "The profile exceeds 256 KB.";
                return null;
            }
        }
        try
        {
            using var document = JsonDocument.Parse(limited.ToArray());
            error = document.RootElement.ValueKind == JsonValueKind.Object ? null : "The file is not a profile (JSON object).";
            return error == null ? document.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            error = "The file is not valid JSON.";
            return null;
        }
    }
}
