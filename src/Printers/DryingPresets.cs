namespace KobraLanMonitor;

/// <summary>
/// Drying settings per material for the ACE dryer (#80): starting values the user can still change.
///
/// Anycubic publishes no drying table for the ACE Pro, and the ACE accepts at most 55 °C. That is
/// below the usual drying temperature for PETG, ABS/ASA, PA and PC (60–80 °C in an oven or a
/// stand-alone dryer), so those presets use the maximum and a longer time instead. Anycubic itself
/// calls drying in the ACE Pro "not optimal" for ASA, ABS, PA and PC.
/// </summary>
public static class DryingPresets
{
    public sealed record Preset(string Id, string Name, int TargetTemp, int Hours, string[] Aliases);

    public static readonly IReadOnlyList<Preset> All =
    [
        new("PLA", "PLA", 45, 6, ["PLA"]),
        new("PETG", "PETG / PET", 55, 8, ["PETG", "PET"]),
        new("TPU", "TPU", 50, 8, ["TPU", "TPE"]),
        new("ABS", "ABS", 55, 8, ["ABS"]),
        new("ASA", "ASA", 55, 8, ["ASA"]),
        new("PA", "PA (nylon)", 55, 12, ["PA", "PA6", "PA12", "PA66", "PAHT", "NYLON"]),
        new("PC", "PC", 55, 12, ["PC"]),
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
    public static Preset? Suggest(IEnumerable<string?> types) =>
        types.Select(Match).OfType<Preset>()
            .OrderBy(p => p.TargetTemp).ThenByDescending(p => p.Hours)
            .FirstOrDefault();
}
