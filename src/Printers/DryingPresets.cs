namespace KobraLanMonitor;

/// <summary>
/// Drying settings per material for the ACE dryer (#80): starting values the user can still change.
///
/// The presets are bounded by the dryer. Some materials need a higher temperature for optimal drying.
/// </summary>
public static class DryingPresets
{
    public const int MinTemp = 35, AceProMaxTemp = 55, Ace2ProMaxTemp = 65;
    public const int DefaultTemp = 50, DefaultMinutes = 480;
    public const int MinMinutes = 60, MaxMinutes = 1440;

    public sealed record Preset(string Id, string Name, int TargetTemp, int Hours, string[] Aliases, int? Ace2TargetTemp = null)
    {
        public int TemperatureFor(int maxTemp) =>
            Math.Min(maxTemp, maxTemp == Ace2ProMaxTemp ? Ace2TargetTemp ?? TargetTemp : TargetTemp);
    }

    public static bool IsValidCycle(int temperature, int minutes, int maxTemp) =>
        temperature >= MinTemp && temperature <= maxTemp && minutes is >= MinMinutes and <= MaxMinutes;

    public static readonly IReadOnlyList<Preset> All =
    [
        new("PLA", "PLA", 45, 6, ["PLA"]),
        new("PETG", "PETG / PET", 55, 8, ["PETG", "PET"], Ace2TargetTemp: 60),
        new("TPU", "TPU", 50, 8, ["TPU", "TPE"]),
        new("ABS", "ABS", 55, 8, ["ABS"], Ace2TargetTemp: 65),
        new("ASA", "ASA", 55, 8, ["ASA"], Ace2TargetTemp: 65),
        new("PA", "PA (nylon)", 55, 12, ["PA", "PA6", "PA12", "PA66", "PAHT", "NYLON"], Ace2TargetTemp: 65),
        new("PC", "PC", 55, 12, ["PC"], Ace2TargetTemp: 65),
        new("PVA", "PVA / BVOH", 50, 10, ["PVA", "BVOH"]),
        new("HIPS", "HIPS", 55, 8, ["HIPS"]),
    ];

    /// <summary>The preset for a slot's material as the printer reports it ("PLA+", "PETG-CF",
    /// "TPU 95A"…): its first word decides. Null for an unknown or empty material.</summary>
    public static Preset? Match(string? type)
    {
        var first = (type ?? "").Split([' ', '-', '+', '_', '/'], StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.ToUpperInvariant();
        return first is null ? null : All.FirstOrDefault(p => p.Aliases.Contains(first));
    }

    /// <summary>The preset for an ACE unit with these materials loaded: the most heat-sensitive one,
    /// so drying never softens a PLA spool sitting next to PETG. With equal temperatures the longest
    /// time wins. Null when no loaded material is known.</summary>
    public static Preset? Suggest(IEnumerable<string?> types, int maxTemp = AceProMaxTemp) =>
        types.Select(Match).OfType<Preset>()
            .OrderBy(p => p.TemperatureFor(maxTemp)).ThenByDescending(p => p.Hours)
            .FirstOrDefault();

    public static (int TargetTemp, int Minutes) Settings(AceBox box) =>
        Suggest(box.Slots?.Select(s => (string?)s.Type) ?? [], box.MaxDryingTemp) is { } preset
            ? (preset.TemperatureFor(box.MaxDryingTemp), preset.Hours * 60)
            : (DefaultTemp, DefaultMinutes);

    public static Preset? Find(string? id) => All.FirstOrDefault(p => p.Id == id);
}
