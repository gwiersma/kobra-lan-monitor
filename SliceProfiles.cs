using System.Text.Json;

namespace KobraLanMonitor;

internal record SlicePreset(Guid Id, string Name, JsonElement Settings);
internal record SaveSlicePreset(string? Name, JsonElement Settings);

internal sealed class SliceProfiles(string dataDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _directory = Path.Combine(dataDirectory, "slicer-profiles");
    private readonly Lock _lock = new();

    private string PathFor(Guid id) => Path.Combine(_directory, $"{id:N}.json");

    public IReadOnlyList<SlicePreset> List()
    {
        lock (_lock)
        {
            if (!Directory.Exists(_directory)) return [];
            return Directory.EnumerateFiles(_directory, "*.json").Select(Read)
                .OfType<SlicePreset>().OrderBy(preset => preset.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public SlicePreset? Find(Guid id)
    {
        lock (_lock) return Read(PathFor(id));
    }

    public SlicePreset? Save(Guid? id, string name, JsonElement settings)
    {
        lock (_lock)
        {
            if (id is { } existing && !File.Exists(PathFor(existing))) return null;
            var preset = new SlicePreset(id ?? Guid.NewGuid(), name, settings);
            Directory.CreateDirectory(_directory);
            var path = PathFor(preset.Id);
            var temporary = path + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(preset, JsonOptions));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
            return preset;
        }
    }

    public bool Delete(Guid id)
    {
        lock (_lock)
        {
            var path = PathFor(id);
            if (!File.Exists(path)) return false;
            File.Delete(path);
            return true;
        }
    }

    private static SlicePreset? Read(string path) => File.Exists(path)
        ? JsonSerializer.Deserialize<SlicePreset>(File.ReadAllText(path), JsonOptions)
        : null;

    internal static string? Validate(JsonElement settings, JsonElement defaults)
    {
        if (settings.ValueKind != JsonValueKind.Object)
            return "Use a JSON object with machine, process and filament settings.";

        var groups = new HashSet<string>();
        foreach (var group in settings.EnumerateObject())
        {
            if (!groups.Add(group.Name) || !defaults.TryGetProperty(group.Name, out var template)
                || group.Value.ValueKind != JsonValueKind.Object)
                return "Use one JSON object each for machine, process and filament settings.";

            var keys = new HashSet<string>();
            foreach (var setting in group.Value.EnumerateObject())
            {
                if (!keys.Add(setting.Name) || !template.TryGetProperty(setting.Name, out var original))
                    return $"Unknown or duplicate setting {group.Name}.{setting.Name}.";
                if (setting.Value.ValueKind != original.ValueKind ||
                    setting.Value.ValueKind == JsonValueKind.Array &&
                    setting.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                    return $"Use the original value type for {group.Name}.{setting.Name}.";
                if (setting.Name is "name" or "inherits" or "from" && setting.Value.GetString() != original.GetString())
                    return $"Keep the supplied value for {group.Name}.{setting.Name}.";
                // Post-processing scripts are commands the slicer may run. Slicer Next 2.0.0.7's CLI
                // doesn't run them, but a future version could, so custom profiles can't set any.
                if (setting.Name == "post_process" && setting.Value.ValueKind == JsonValueKind.Array
                    && setting.Value.EnumerateArray().Any(item => !string.IsNullOrWhiteSpace(item.GetString())))
                    return $"Post-processing scripts are not allowed ({group.Name}.post_process).";
            }

            foreach (var setting in template.EnumerateObject())
                if (!keys.Contains(setting.Name)) return $"Missing setting {group.Name}.{setting.Name}.";
        }
        return groups.Count == 3 ? null : "Include machine, process and filament settings.";
    }
}
