using System.Globalization;

namespace Kobracharmer;

/// <summary>One filament of the G-code (0-based, as T0, T1, ...) printed from one ACE slot.</summary>
public record SlotAssignment(int Filament, int Box, int Slot);

/// <summary>A filament of the G-code with the slot it will print from, and anything to check.</summary>
public record FilamentMapping(int Filament, string? Type, string? Colour, double? Grams, SlotAssignment? Assignment,
    string? SlotType, string? SlotColour, string? Warning);

/// <summary>
/// Maps G-code filaments to ACE slots for the print start (#25).
///
/// Message format, from community captures of Anycubic Slicer Next and the official app (Rinkhals
/// docs/firmware/mqtt.md, Kobralink docs/protocol.md, kobracontrol ace.py, KX-Bridge): print/start
/// data carries "ams_settings": {"use_ams": true, "ams_box_mapping": [{"paint_index": filament,
/// "ams_index": box * 4 + slot, "paint_color": [r,g,b,a], "ams_color": [r,g,b,a],
/// "material_type": "PLA"}]}. The printer refuses a mapping to an empty or missing slot. A spool
/// holder next to an ACE (box -1, Kobra X) shifts the ACE numbers; this app reports only ACE units,
/// so that set-up isn't supported.
/// </summary>
public static class AceMapping
{
    /// <summary>The ACE reports what is left as a percentage; grams assume a 1 kg spool until the user gives another weight (#58, SpoolBook).</summary>
    public const int SpoolGrams = 1000;

    /// <summary>The filaments the G-code uses: those with usage above zero, or all of them without usage data.</summary>
    public static int[] UsedFilaments(GcodeMetadata? metadata)
    {
        if (metadata == null) return [];
        var count = new[] { metadata.FilamentColours.Count, metadata.FilamentTypes.Count,
            metadata.FilamentMmPerFilament.Count, metadata.FilamentGramsPerFilament.Count }.Max();
        var usage = metadata.FilamentMmPerFilament.Count > 0 ? metadata.FilamentMmPerFilament : metadata.FilamentGramsPerFilament;
        return Enumerable.Range(0, count).Where(index => usage.Count == 0 || index < usage.Count && usage[index] > 0).ToArray();
    }

    public static bool IsMultiColour(GcodeMetadata? metadata) => UsedFilaments(metadata).Length > 1;

    /// <summary>
    /// The suggested slot per used filament: a ready slot with the same material family, the nearest
    /// colour first, each slot used once when possible. Filaments without a ready slot get none.
    /// </summary>
    public static List<SlotAssignment> Suggest(GcodeMetadata? metadata, IReadOnlyList<AceBox> boxes)
    {
        var slots = Slots(boxes).Where(item => item.Slot.Usable && !string.IsNullOrWhiteSpace(item.Slot.Type)).ToList();
        var taken = new HashSet<(int, int)>();
        var result = new List<SlotAssignment>();
        foreach (var filament in UsedFilaments(metadata))
        {
            var type = At(metadata!.FilamentTypes, filament);
            var colour = Rgb(At(metadata.FilamentColours, filament));
            var best = slots
                .OrderBy(item => taken.Contains((item.Box, item.Slot.Index)) ? 1 : 0)
                .ThenBy(item => SameFamily(type, item.Slot.Type) ? 0 : 1)
                .ThenBy(item => colour is { } wanted && Rgb(item.Slot.ColorHex) is { } have ? Distance(wanted, have) : 0)
                .FirstOrDefault();
            if (best.Slot == null) continue;
            taken.Add((best.Box, best.Slot.Index));
            result.Add(new SlotAssignment(filament, best.Box, best.Slot.Index));
        }
        return result;
    }

    /// <summary>The used filaments with their assigned slot and a warning where something doesn't fit.</summary>
    public static List<FilamentMapping> Describe(GcodeMetadata? metadata, IReadOnlyList<SlotAssignment> mapping,
        IReadOnlyList<AceBox> boxes)
    {
        var result = new List<FilamentMapping>();
        foreach (var filament in UsedFilaments(metadata))
        {
            var type = At(metadata!.FilamentTypes, filament);
            var colour = At(metadata.FilamentColours, filament);
            var grams = filament < metadata.FilamentGramsPerFilament.Count ? metadata.FilamentGramsPerFilament[filament] : (double?)null;
            var assignment = mapping.FirstOrDefault(item => item.Filament == filament);
            var slot = assignment == null ? null : Find(boxes, assignment);
            string? warning = null;
            if (assignment == null) warning = boxes.Count == 0 ? "No ACE reported by the printer." : "No slot chosen.";
            else if (slot == null) warning = $"ACE {assignment.Box + 1} slot {assignment.Slot + 1} isn't reported by the printer.";
            else if (!slot.Usable || string.IsNullOrWhiteSpace(slot.Type)) warning = $"ACE {assignment.Box + 1} slot {assignment.Slot + 1} is empty.";
            else if (!SameFamily(type, slot.Type)) warning = $"The G-code expects {type}, the slot holds {slot.Type}.";
            else warning = LowFilament(assignment, slot, grams);
            result.Add(new FilamentMapping(filament, type, colour, grams, assignment, slot?.Type, slot?.ColorHex, warning));
        }
        return result;
    }

    /// <summary>
    /// A warning when the slot's reported remainder (as grams of a 1 kg spool) is less than the
    /// G-code needs. An estimate: the spool may be smaller or larger, so it warns but doesn't refuse.
    /// </summary>
    public static string? LowFilament(SlotAssignment assignment, FilamentSlot slot, double? grams)
    {
        if (slot.RemainingGrams is not int left || grams is not double needed || needed <= 0) return null;
        return left >= needed ? null
            : $"ACE {assignment.Box + 1} slot {assignment.Slot + 1} has about {(slot.RemainingPercent is int percent ? $"{percent}% left (~{left} g on a {(slot.SpoolGrams == SpoolGrams ? "1 kg" : $"{slot.SpoolGrams} g")} spool)" : $"{left} g left")}; this print needs {needed:0} g.";
    }

    /// <summary>
    /// The warnings for a waiting job: the saved mapping, or the suggestion for multi-colour prints.
    /// Single-colour prints without a saved mapping have none to check.
    /// </summary>
    public static string[] Warnings(GcodeMetadata? metadata, List<SlotAssignment>? saved, IReadOnlyList<AceBox> boxes)
    {
        var mapping = saved ?? (IsMultiColour(metadata) ? Suggest(metadata, boxes) : null);
        if (mapping == null || boxes.Count == 0) return [];
        return Describe(metadata, mapping, boxes).Select(item => item.Warning).OfType<string>().ToArray();
    }

    /// <summary>
    /// The slots a print takes its filament from: the saved mapping, the suggestion for a multi-colour
    /// print, or the loaded slot for a single-colour one. Null when that isn't known.
    /// </summary>
    public static List<SlotAssignment>? FeedingSlots(GcodeMetadata? metadata, List<SlotAssignment>? saved, IReadOnlyList<AceBox> boxes)
    {
        if (saved != null) return saved;
        var used = UsedFilaments(metadata);
        if (used.Length > 1) return Suggest(metadata, boxes);
        return used.Length == 1 && boxes.FirstOrDefault(box => box.LoadedSlot >= 0) is { LoadedSlot: int loaded } feeding
            ? [new SlotAssignment(used[0], feeding.Id, loaded)] : null;
    }

    /// <summary>
    /// Why this print would run out of filament, or null. Checks the slots the print will use: the saved
    /// mapping, the suggestion for a multi-colour print, or the loaded slot for a single-colour one.
    /// A slot without a reported remainder never counts as short. With the ACE's run-out refill on, other
    /// spools of the same material and colour count too.
    /// </summary>
    public static string? Shortage(GcodeMetadata? metadata, List<SlotAssignment>? saved, IReadOnlyList<AceBox> boxes)
    {
        var used = UsedFilaments(metadata);
        if (metadata == null || used.Length == 0) return null;
        var mapping = FeedingSlots(metadata, saved, boxes);

        foreach (var use in (mapping ?? []).GroupBy(item => (item.Box, item.Slot)))
        {
            var needed = use.Sum(item => item.Filament < metadata.FilamentGramsPerFilament.Count
                ? metadata.FilamentGramsPerFilament[item.Filament]
                : used.Length == 1 ? metadata.FilamentGrams ?? 0 : 0);
            if (needed <= 0 || Find(boxes, use.First()) is not { RemainingGrams: int left } slot) continue;
            var box = boxes.First(item => item.Id == use.Key.Box);
            var refills = box.AutoFeed == true
                ? (box.Slots ?? []).Where(other => other.Index != slot.Index && other.Usable
                    && other.Type == slot.Type && other.ColorHex == slot.ColorHex).ToArray()
                : [];
            if (refills.Any(other => other.RemainingGrams == null)) continue;
            var total = left + refills.Sum(other => other.RemainingGrams ?? 0);
            if (total < needed)
                return $"ACE {use.Key.Box + 1} slot {use.Key.Slot + 1} has about {left} g left"
                    + (refills.Length > 0 ? $" ({total} g with the matching spools)" : "") + $", this print needs {needed:0} g.";
        }
        return null;
    }

    /// <summary>Checks a mapping someone chose: known filaments, each once, slots that exist.</summary>
    public static string? Validate(GcodeMetadata? metadata, IReadOnlyList<SlotAssignment> mapping, IReadOnlyList<AceBox> boxes)
    {
        var used = UsedFilaments(metadata);
        if (mapping.Count > 16) return "Too many filaments.";
        if (mapping.Select(item => item.Filament).Distinct().Count() != mapping.Count) return "Each filament can have one slot.";
        foreach (var item in mapping)
        {
            if (!used.Contains(item.Filament)) return $"The G-code doesn't use filament {item.Filament + 1}.";
            if (item.Box is < 0 or > 3 || item.Slot is < 0 or > 3) return "ACE boxes and slots are numbered 1–4.";
            if (boxes.Count > 0 && Find(boxes, item) == null) return $"ACE {item.Box + 1} slot {item.Slot + 1} isn't reported by the printer.";
        }
        return null;
    }

    /// <summary>
    /// The ams_settings for the print start, or null to send none. Fails when a mapped slot is empty or
    /// missing, because the printer refuses those.
    /// </summary>
    public static (object? Settings, string? Error) ForPrintStart(GcodeMetadata? metadata, List<SlotAssignment>? saved,
        IReadOnlyList<AceBox> boxes)
    {
        var mapping = saved ?? (IsMultiColour(metadata) ? Suggest(metadata, boxes) : null);
        if (mapping == null || mapping.Count == 0)
            return IsMultiColour(metadata) ? (null, "This multi-colour print needs ACE slots, but none are loaded or reported.") : (null, null);
        var used = UsedFilaments(metadata);
        if (used.Except(mapping.Select(item => item.Filament)).FirstOrDefault(-1) is var missing and >= 0)
            return (null, $"Filament {missing + 1} of this print has no ACE slot.");

        var entries = new List<object>();
        foreach (var item in mapping.OrderBy(item => item.Filament))
        {
            var slot = Find(boxes, item);
            if (slot == null) return (null, $"ACE {item.Box + 1} slot {item.Slot + 1} isn't reported by the printer.");
            if (!slot.Usable || string.IsNullOrWhiteSpace(slot.Type)) return (null, $"ACE {item.Box + 1} slot {item.Slot + 1} is empty.");
            entries.Add(new
            {
                paint_index = item.Filament,
                ams_index = item.Box * 4 + item.Slot,
                paint_color = Rgba(At(metadata?.FilamentColours ?? [], item.Filament)),
                ams_color = Rgba(slot.ColorHex),
                material_type = slot.Type,
            });
        }
        return (new { use_ams = true, ams_box_mapping = entries }, null);
    }

    /// <summary>
    /// The same for a file on the printer's storage. Without G-code to read (<paramref name="metadata"/>) only
    /// one slot can be chosen, for a print in one filament.
    /// </summary>
    public static (object? Settings, string? Error) ForStoredFile(GcodeMetadata? metadata, List<SlotAssignment>? slots, IReadOnlyList<AceBox> boxes)
    {
        if (slots is not { Count: > 0 }) return (null, null);
        if (UsedFilaments(metadata).Length > 0)
            return Validate(metadata, slots, boxes) is { } error ? (null, error) : ForPrintStart(metadata, slots, boxes);
        return slots is [{ Filament: 0 }] ? ForPrintStart(null, slots, boxes) : (null, "Choose one slot for this file.");
    }

    private static IEnumerable<(int Box, FilamentSlot Slot)> Slots(IReadOnlyList<AceBox> boxes) =>
        boxes.SelectMany(box => (box.Slots ?? []).Select(slot => (box.Id, slot)));

    private static FilamentSlot? Find(IReadOnlyList<AceBox> boxes, SlotAssignment item) =>
        boxes.FirstOrDefault(box => box.Id == item.Box)?.Slots?.FirstOrDefault(slot => slot.Index == item.Slot);

    private static string? At(IReadOnlyList<string> list, int index) =>
        index < list.Count && !string.IsNullOrWhiteSpace(list[index]) ? list[index].Trim().Trim('"') : null;

    /// <summary>"PLA", "PLA+", "PLA Silk" and "PLA-CF" are one family; an unknown type fits anything.</summary>
    internal static bool SameFamily(string? a, string? b)
    {
        static string Family(string text) => new(text.Trim().ToUpperInvariant().TakeWhile(char.IsLetter).ToArray());
        return string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b) || Family(a) == Family(b);
    }

    private static (int R, int G, int B)? Rgb(string? hex)
    {
        var text = hex?.Trim().Trim('"').TrimStart('#');
        return text is { Length: >= 6 } && int.TryParse(text[..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
            ? ((value >> 16) & 255, (value >> 8) & 255, value & 255) : null;
    }

    private static int[] Rgba(string? hex) => Rgb(hex) is var (r, g, b) ? [r, g, b, 255] : [255, 255, 255, 255];

    private static double Distance((int R, int G, int B) a, (int R, int G, int B) b) =>
        Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
}
