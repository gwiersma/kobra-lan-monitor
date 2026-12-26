using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kobracharmer;

/// <summary>What is known about the spool in one slot, from the user or the printer, and how that spool looked at the time.</summary>
/// <param name="FullGrams">Filament on this spool when it is full.</param>
/// <param name="LeftGrams">What is left, for a spool the printer has no amount for (any more). Prints are taken off.</param>
/// <param name="FromTag">The printer read this spool from its tag.</param>
/// <param name="Percent">The last percentage the printer reported.</param>
/// <param name="Away">The ACE restarted and hasn't shown this spool again yet.</param>
public record SpoolNote(int FullGrams, double? LeftGrams, bool FromTag, string Type, string ColorHex, int? Percent, bool Away = false);

/// <summary>
/// The weight and what is left per spool. A spool counts as 1 kg until the user says otherwise, and the note goes when
/// another spool comes in: the slot was empty, another tag was read, or there is suddenly more on it.
/// Kept in spools.json.
/// </summary>
public class SpoolBook(string dataDirectory)
{
    public const int MinGrams = 50, MaxGrams = 1100;

    private readonly Lock _lock = new();
    private Dictionary<string, SpoolNote>? _notes;

    private string FilePath => Path.Combine(dataDirectory, "spools.json");
    private Dictionary<string, SpoolNote> Notes => _notes ??= Load();
    private static string Key(string printerId, int box, int slot) => $"{printerId}/{box}/{slot}";

    // The slots of each ACE that held a spool in the last report.
    private readonly Dictionary<string, HashSet<int>> _loaded = [];

    /// <summary>The ACE units with the weights filled in. Drops the note of every spool that was changed.</summary>
    public IReadOnlyList<AceBox> Apply(string printerId, IReadOnlyList<AceBox> boxes)
    {
        lock (_lock)
        {
            var changed = false;
            var result = boxes.Select(box =>
            {
                if (box.Slots == null) return box;
                var restarting = IsRestarting(printerId, box);
                return box with { Slots = box.Slots.Select(slot => Apply(Key(printerId, box.Id, slot.Index), slot, restarting, ref changed)).ToList() };
            }).ToArray();
            if (changed) Save();
            return result;
        }
    }

    // Nobody takes two spools out between two reports: then the ACE itself went away for a moment (#186).
    private bool IsRestarting(string printerId, AceBox box)
    {
        var id = $"{printerId}/{box.Id}";
        var before = _loaded.GetValueOrDefault(id);
        _loaded[id] = box.Slots!.Where(slot => !slot.IsEmpty).Select(slot => slot.Index).ToHashSet();
        return box.Slots!.Count(slot => slot.IsEmpty && (before?.Contains(slot.Index)
            ?? Notes.TryGetValue(Key(printerId, box.Id, slot.Index), out var note) && !note.Away)) >= 2;
    }

    private FilamentSlot Apply(string key, FilamentSlot slot, bool restarting, ref bool changed)
    {
        var plain = slot with { SpoolGrams = AceMapping.SpoolGrams, LeftGrams = null };
        var note = Notes.GetValueOrDefault(key);
        if (note != null && slot.IsEmpty && (restarting || note.Away))
        {
            if (!note.Away)
            {
                Notes[key] = note with { Away = true };
                changed = true;
            }
            return plain;
        }
        if (note != null && IsOtherSpool(note, slot))
        {
            Notes.Remove(key);
            changed = true;
            note = null;
        }
        if (note == null)
        {
            // Remembered from here on, because the ACE forgets the amount when it restarts (#186).
            if (slot.IsEmpty || slot.RemainingPercent == null) return plain;
            note = new(AceMapping.SpoolGrams, null, slot.FromTag, slot.Type, slot.ColorHex, null);
        }
        var seen = note with
        {
            Type = slot.Type, ColorHex = slot.ColorHex, FromTag = slot.FromTag, Away = false,
            Percent = slot.RemainingPercent ?? note.Percent,
            // The printer's own amount wins. When it no longer has one, go on from the last it gave.
            LeftGrams = slot.RemainingPercent != null ? null : note.LeftGrams ?? note.Percent * note.FullGrams / 100.0,
        };
        if (!Notes.TryGetValue(key, out var stored) || seen != stored)
        {
            Notes[key] = seen;
            changed = true;
        }
        return slot with { SpoolGrams = seen.FullGrams, LeftGrams = seen.LeftGrams };
    }

    internal static bool IsOtherSpool(SpoolNote note, FilamentSlot slot) =>
        slot.IsEmpty
        // Back after a restart: anything that looks different was swapped meanwhile.
        || note.Away && (note.FromTag != slot.FromTag || note.Type != slot.Type || note.ColorHex != slot.ColorHex)
        // A tag that is read where there was none, or that says something else. A change by hand is the same spool.
        || slot.FromTag && (!note.FromTag || note.Type != slot.Type || note.ColorHex != slot.ColorHex)
        // Filament never comes back; a few percent is the printer's own rounding.
        || slot.RemainingPercent is int now && note.Percent is int before && now > before + 3;

    public void Set(string printerId, int box, FilamentSlot slot, int fullGrams, double? leftGrams)
    {
        lock (_lock)
        {
            var key = Key(printerId, box, slot.Index);
            if (fullGrams == AceMapping.SpoolGrams && leftGrams == null) Notes.Remove(key);
            else Notes[key] = new SpoolNote(fullGrams, leftGrams, slot.FromTag, slot.Type, slot.ColorHex, slot.RemainingPercent);
            Save();
        }
    }

    /// <summary>Takes a finished print off the spools whose amount the user keeps by hand.</summary>
    public void Use(string printerId, IEnumerable<(int Box, int Slot, double Grams)> used)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var (box, slot, grams) in used)
            {
                var key = Key(printerId, box, slot);
                if (grams <= 0 || !Notes.TryGetValue(key, out var note) || note.LeftGrams is not double left) continue;
                Notes[key] = note with { LeftGrams = Math.Max(0, left - grams) };
                changed = true;
            }
            if (changed) Save();
        }
    }

    private Dictionary<string, SpoolNote> Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, SpoolNote>>(File.ReadAllText(FilePath)) ?? [] : [];
        }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            return [];
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(dataDirectory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Notes));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

internal static class SpoolEndpoints
{
    /// <param name="Type">Material, or null to leave it as it is.</param>
    /// <param name="Color">"#RRGGBB", or null to leave it as it is.</param>
    public record SpoolRequest(int BoxId, int Slot, string? Type, string? Color, int? FullGrams, double? LeftGrams);

    internal static string? Validate(SpoolRequest request)
    {
        if (request.FullGrams is < SpoolBook.MinGrams or > SpoolBook.MaxGrams)
            return $"A full spool holds {SpoolBook.MinGrams} to {SpoolBook.MaxGrams} g: the ACE takes spools of up to 1 kg.";
        if (request.LeftGrams is { } left && !(left >= 0 && left <= (request.FullGrams ?? AceMapping.SpoolGrams)))
            return "What is left can't be more than a full spool.";
        if (request.Type is { } type && (type.Trim().Length is 0 or > 24 || type.Any(char.IsControl))) return "Choose a material.";
        if (request.Color is { } color && !System.Text.RegularExpressions.Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$")) return "Choose a colour.";
        return null;
    }

    internal static void MapSpoolEndpoints(this WebApplication app) =>
        app.MapPut("/api/ace/spool", async (SpoolRequest request, AppSettings settings, PrinterState state, SpoolBook spools,
            MqttMonitorService mqtt, CancellationToken ct) =>
        {
            if (Validate(request) is { } error) return Results.BadRequest(new { error });
            if (settings.ActivePrinterId is not { } printerId) return Results.NotFound(new { error = "No active printer." });
            FilamentSlot? Slot() => state.AceBoxes.FirstOrDefault(box => box.Id == request.BoxId)?.Slots?.FirstOrDefault(slot => slot.Index == request.Slot);
            if (Slot() is not { } slot) return Results.NotFound(new { error = "The ACE doesn't report this slot." });

            var type = request.Type?.Trim().ToUpperInvariant() ?? slot.Type;
            var color = request.Color?.ToUpperInvariant() ?? slot.ColorHex;
            if (type != slot.Type.ToUpperInvariant() || color != slot.ColorHex)
            {
                if (slot.IsEmpty) return Results.Conflict(new { error = "This slot is empty. Put a spool in first." });
                // The running print was matched to these slots.
                if (PrinterStates.IsBusy(state.State)) return Results.Conflict(new { error = "The printer is busy. Change the material and colour after this print." });
                if (!await mqtt.SendSlotInfoAsync(request.BoxId, request.Slot, type, color, ct))
                    return Results.Json(new { error = "No live connection to the printer." }, statusCode: StatusCodes.Status503ServiceUnavailable);
                // The printer doesn't answer a refusal, so wait until its report shows the change.
                var deadline = DateTime.UtcNow.AddSeconds(8);
                while (Slot() is { } now && (now.Type.ToUpperInvariant() != type || now.ColorHex != color))
                {
                    if (DateTime.UtcNow > deadline)
                        return Results.Json(new { error = "The printer did not take over the material and colour." + (slot.FromTag ? " It reads them from the tag on this spool." : "") },
                            statusCode: StatusCodes.Status502BadGateway);
                    await Task.Delay(200, ct);
                }
            }
            if (Slot() is { IsEmpty: false } current)
            {
                spools.Set(printerId, request.BoxId, current, request.FullGrams ?? AceMapping.SpoolGrams,
                    current.RemainingPercent == null ? request.LeftGrams : null);
                state.RefreshSpools();
            }
            return Results.Ok(new { ok = true });
        });
}
