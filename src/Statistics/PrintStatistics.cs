using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kobracharmer;

/// <summary>
/// Lifetime print statistics of one printer (#115), kept apart from the queue so removing finished
/// jobs never lowers them. Every print counts once, when the printer reports how it ended.
/// </summary>
public class PrinterStatistics
{
    /// <summary>Every print that ended: finished, failed or cancelled.</summary>
    public int Prints { get; set; }
    /// <summary>Prints that failed or were cancelled (also counted in <see cref="Prints"/>).</summary>
    public int PrintsFailed { get; set; }
    /// <summary>Prints without G-code metadata (started outside the queue): counted, without grams.</summary>
    public int PrintsWithoutFilamentData { get; set; }
    public double PrintSeconds { get; set; }
    public double FilamentGrams { get; set; }
    /// <summary>Cost at the price per kg that was set when each print ended.</summary>
    public double FilamentCost { get; set; }
    /// <summary>Filament through the current nozzle, and the abrasive part of it (CF/GF).</summary>
    public double NozzleGrams { get; set; }
    public double NozzleAbrasiveGrams { get; set; }
    public DateTimeOffset? NozzleReplacedAt { get; set; }

    /// <summary>The print in progress. Stored, so a restart mid-print neither loses nor doubles it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActivePrint? Current { get; set; }
}

/// <summary>What is known about the running print. Grams and types come from the queue job's G-code.</summary>
public class ActivePrint
{
    public string? FileName { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public int MaxProgress { get; set; }
    public int MaxElapsedSeconds { get; set; }
    public double[]? GramsPerFilament { get; set; }
    public string[]? FilamentTypes { get; set; }
    /// <summary>Which ACE slot feeds which filament, for taking the print off the spools.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SlotAssignment>? Slots { get; set; }

    /// <summary>Grams this print took per slot. A failed print used roughly its progress share.</summary>
    public IEnumerable<(int Box, int Slot, double Grams)> UsedPerSlot(bool ok) => (Slots ?? [])
        .Where(item => GramsPerFilament != null && item.Filament < GramsPerFilament.Length)
        .Select(item => (item.Box, item.Slot, GramsPerFilament![item.Filament] * (ok ? 1.0 : MaxProgress / 100.0)));
}

/// <summary>The printer as the statistics see it, plus the G-code metadata of the matching queue job.</summary>
public record StatisticsObservation(bool Connected, string? State, string? FileName, int? Progress, int? ElapsedSeconds);

/// <summary>Filament prices for the cost total: per material type, with a fallback for the rest.</summary>
public class FilamentPrices
{
    /// <summary>ISO currency code, used as the unit of the cost sensor.</summary>
    public string Currency { get; set; } = "EUR";
    /// <summary>Price per kg for types without their own price. Null: those prints add no cost.</summary>
    public double? DefaultPerKg { get; set; }
    public Dictionary<string, double> PerKg { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Case-insensitive by hand: a dictionary read back from settings.json has the default comparer.
    public double? PriceFor(string? type) =>
        type == null ? DefaultPerKg
            : PerKg.FirstOrDefault(p => string.Equals(p.Key, type.Trim(), StringComparison.OrdinalIgnoreCase)) is { Key: not null } match
                ? match.Value : DefaultPerKg;
}

/// <summary>Pure counting rules: no I/O, so every transition is unit-testable.</summary>
public static class PrintStatisticsRules
{
    /// <summary>Carbon or glass fibre filled types (PLA-CF, PA6-CF, PAHT-CF, PC-GF, ...), which wear a nozzle faster.</summary>
    public static bool IsAbrasive(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        var parts = type.ToUpperInvariant().Split(['-', ' ', '_', '+', '/'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(part => part.EndsWith("CF", StringComparison.Ordinal) || part.EndsWith("GF", StringComparison.Ordinal));
    }

    /// <summary>
    /// Feeds one observation in. Returns true when the statistics changed and should be saved.
    /// A busy state starts tracking a print; finished/failed/cancelled ends and counts it. An idle
    /// state while a print was tracked means its end was missed: it counts as failed.
    /// </summary>
    public static bool Observe(PrinterStatistics stats, StatisticsObservation printer, GcodeMetadata? metadata,
        FilamentPrices prices, DateTimeOffset now)
    {
        if (!printer.Connected || printer.State == null) return false;
        var state = printer.State;

        if (PrinterStates.IsBusy(state))
        {
            var current = stats.Current;
            var changed = false;
            if (current == null || current.FileName != printer.FileName && printer.FileName != null && current.FileName != null)
            {
                // A different file while one was tracked: the first one's end was never seen.
                if (current != null) Count(stats, current, ok: false, prices, now);
                current = stats.Current = new ActivePrint { FileName = printer.FileName, StartedAt = now };
                changed = true;
            }
            current.FileName ??= printer.FileName;
            if (current.GramsPerFilament == null && metadata != null && Grams(metadata) is { } grams)
            {
                current.GramsPerFilament = grams;
                current.FilamentTypes = metadata.FilamentTypes.ToArray();
                changed = true;
            }
            if (printer.Progress is int progress && progress > current.MaxProgress)
            {
                current.MaxProgress = Math.Clamp(progress, 0, 100);
                changed = true;
            }
            if (printer.ElapsedSeconds is int elapsed && elapsed > current.MaxElapsedSeconds)
            {
                current.MaxElapsedSeconds = elapsed;
                changed = true;
            }
            return changed;
        }

        if (stats.Current is not { } ended) return false;
        // The final report still carries the print's elapsed time.
        if (printer.ElapsedSeconds is int finalElapsed && finalElapsed > ended.MaxElapsedSeconds) ended.MaxElapsedSeconds = finalElapsed;
        if (PrinterStates.FinishedOk.Contains(state)) Count(stats, ended, ok: true, prices, now);
        else if (PrinterStates.FinishedFailed.Contains(state) || PrinterStates.PlainIdle.Contains(state))
            Count(stats, ended, ok: false, prices, now);
        else return false; // unknown state: wait
        stats.Current = null;
        return true;
    }

    private static void Count(PrinterStatistics stats, ActivePrint print, bool ok, FilamentPrices prices, DateTimeOffset? now = null)
    {
        stats.Prints++;
        if (!ok) stats.PrintsFailed++;
        // The printer's own elapsed counter; without one, the time this app saw the print running.
        stats.PrintSeconds += print.MaxElapsedSeconds > 0 ? print.MaxElapsedSeconds
            : now is { } end && end > print.StartedAt ? (end - print.StartedAt).TotalSeconds : 0;

        if (print.GramsPerFilament is not { } grams)
        {
            stats.PrintsWithoutFilamentData++;
            return;
        }
        // A failed or cancelled print used roughly its progress share.
        var share = ok ? 1.0 : print.MaxProgress / 100.0;
        for (var i = 0; i < grams.Length; i++)
        {
            var used = grams[i] * share;
            var type = print.FilamentTypes is { } types && i < types.Length ? types[i]
                : print.FilamentTypes is [var only] ? only : null;
            stats.FilamentGrams += used;
            stats.NozzleGrams += used;
            if (IsAbrasive(type)) stats.NozzleAbrasiveGrams += used;
            if (prices.PriceFor(type) is { } perKg) stats.FilamentCost += used / 1000 * perKg;
        }
    }

    /// <summary>Grams per filament from the G-code, or the single total for a one-filament print.</summary>
    private static double[]? Grams(GcodeMetadata metadata) =>
        metadata.FilamentGramsPerFilament.Count > 0 && metadata.FilamentGramsPerFilament.Any(g => g > 0)
            ? metadata.FilamentGramsPerFilament.ToArray()
            : metadata.FilamentGrams is double total && total > 0 ? [total] : null;

    public static void NozzleReplaced(PrinterStatistics stats, DateTimeOffset now)
    {
        stats.NozzleGrams = 0;
        stats.NozzleAbrasiveGrams = 0;
        stats.NozzleReplacedAt = now;
    }
}

/// <summary>Persists all printers' statistics as statistics.json in the data directory.</summary>
public class PrintStatisticsStore(string dataDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private string FilePath => Path.Combine(dataDirectory, "statistics.json");

    public Dictionary<string, PrinterStatistics> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new();
            return JsonSerializer.Deserialize<Dictionary<string, PrinterStatistics>>(File.ReadAllText(FilePath), JsonOptions) ?? new();
        }
        catch (JsonException)
        {
            // Keep the broken file instead of overwriting the totals with zeroes.
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            return new();
        }
    }

    public void Save(IReadOnlyDictionary<string, PrinterStatistics> statistics)
    {
        Directory.CreateDirectory(dataDirectory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(statistics, JsonOptions));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
