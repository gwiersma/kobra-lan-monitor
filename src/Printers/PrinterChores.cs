using System.Text.Json;

namespace Kobracharmer;

/// <summary>What the ACE does with the filament of one slot, from its "feed_status".</summary>
/// <param name="Type">1 loading, 2 unloading, 3 cancelled, 4 taking the rest out.</param>
/// <param name="Status">1 heating the nozzle, 2 unloading, 3 loading, up to 9 for the steps after it; 10 and higher is done.</param>
public record FilamentFeed(int Box, int Slot, int Type, int Status, int? Code, DateTimeOffset Since)
{
    public bool Failed => Code is >= 10000 and <= 19999;
    public bool Loading => Type == 1;
    public string Step => Failed ? "failed" : Type == 3 ? "cancelled" : Status switch { >= 10 => "done", 1 => "heating", 2 => "unloading", 3 => "loading", > 3 => "finishing", _ => "none" };

    /// <summary>Loading takes a few minutes. A status that stays longer is a leftover, which must not block the printer for good.</summary>
    internal bool IsActive(DateTimeOffset now) => !Failed && Type is 1 or 2 && Status is >= 1 and <= 9 && now - Since < TimeSpan.FromMinutes(15);
}

public record CalibrationResult(string Item, string State, string? Error);

/// <summary>The calibration that the printer reports: "running", "completed" or "failed".</summary>
public record CalibrationProgress(string Status, string? Item, int? RemainingSeconds, IReadOnlyList<CalibrationResult> Results, DateTimeOffset At)
{
    // The app keeps asking while one runs, so a report that stays away means it is over.
    internal bool IsActive(DateTimeOffset now) => Status == "running" && now - At < TimeSpan.FromMinutes(3);
}

/// <summary>
/// Work for an idle printer that isn't a print: loading and unloading filament, and calibrating. Commands as
/// Anycubic Slicer Next's workbench (2.0.0.7) sends them.
/// </summary>
internal sealed class PrinterChores(MqttMonitorService mqtt, PrinterState state, PrintQueueService queue)
{
    public static readonly string[] Calibrations = ["auto_leveling", "shaper_calibration", "pid_calibration", "active_noise_reduction"];
    private const int AcePro = 40001;

    public async Task<PrinterMoves.Outcome> FeedAsync(int boxId, int slotIndex, string? action, CancellationToken ct)
    {
        var type = action switch { "load" => 1, "unload" => 2, "cancel" => 3, _ => 0 };
        if (type == 0) return new(StatusCodes.Status400BadRequest, "Choose load, unload or cancel.");
        var box = state.AceBoxes.FirstOrDefault(item => item.Id == boxId);
        if (box?.Slots?.FirstOrDefault(item => item.Index == slotIndex) is not { } slot)
            return new(StatusCodes.Status400BadRequest, "The printer does not report this slot.");

        if (type == 3)
        {
            if (state.Feed?.IsActive(DateTimeOffset.UtcNow) != true)
                return new(StatusCodes.Status409Conflict, "No filament is being loaded or unloaded.");
            return Answer(await mqtt.FeedFilamentAsync(boxId, slotIndex, type, printer => printer.Feed?.IsActive(DateTimeOffset.UtcNow) != true, ct));
        }
        if (type == 1 && (!slot.Usable || slot.Type == "")) return new(StatusCodes.Status400BadRequest, "This slot is empty.");
        if (type == 2 && box.ModelId == AcePro) return new(StatusCodes.Status400BadRequest, "This ACE cannot unload on command. Use the printer's screen.");
        if (type == 2 && box.LoadedSlot != slotIndex) return new(StatusCodes.Status400BadRequest, "The filament of this slot is not loaded.");

        return await WhenIdleAsync(async () =>
        {
            var before = state.Feed;
            return await mqtt.FeedFilamentAsync(boxId, slotIndex, type,
                printer => printer.Feed is { } now && now != before && (now.Box, now.Slot, now.Type) == (boxId, slotIndex, type), ct);
        }, () => state.Feed is { Failed: true } failed ? $"The printer could not do this (code {failed.Code}). Look at its screen." : null);
    }

    public async Task<PrinterMoves.Outcome> CalibrateAsync(IReadOnlyList<string>? items, CancellationToken ct)
    {
        if (items is not { Count: > 0 } || items.Except(Calibrations).Any())
            return new(StatusCodes.Status400BadRequest, "Choose at least one calibration.");
        // Always in the same order, whatever order they were chosen in.
        var chosen = Calibrations.Where(items.Contains).ToArray();
        return await WhenIdleAsync(() =>
        {
            var before = DateTimeOffset.UtcNow;
            return mqtt.StartCalibrationAsync(chosen, printer => printer.Calibration is { Status: "running" or "failed" } now && now.At >= before, ct);
        }, () => state.Calibration is { Status: "failed" } failed
            ? $"The printer could not calibrate: {failed.Results.Select(item => item.Error).FirstOrDefault(error => !string.IsNullOrEmpty(error)) ?? "no reason given"}" : null);
    }

    // The motion lock keeps the queue and the arrow buttons away until the printer itself reports that it is busy.
    private async Task<PrinterMoves.Outcome> WhenIdleAsync(Func<Task<PrintSettingsOutcome>> run, Func<string?> failure)
    {
        if (!state.CanMove) return new(StatusCodes.Status409Conflict, "This needs a connected, idle printer.");
        if (queue.IsStartingPrint) return new(StatusCodes.Status409Conflict, "The queue is starting a print.");
        if (mqtt.Moving || !mqtt.MotionLock.Wait(0))
            return new(StatusCodes.Status409Conflict, "The printer is still moving, calibrating or loading filament.");
        try
        {
            var outcome = Answer(await run());
            return outcome.Ok && failure() is { } error ? new(StatusCodes.Status409Conflict, error) : outcome;
        }
        finally { mqtt.MotionLock.Release(); }
    }

    private static PrinterMoves.Outcome Answer(PrintSettingsOutcome outcome) => outcome switch
    {
        PrintSettingsOutcome.Confirmed => new(StatusCodes.Status200OK, null),
        PrintSettingsOutcome.Refused => new(StatusCodes.Status409Conflict, "The printer refused this."),
        PrintSettingsOutcome.Unconfirmed => new(StatusCodes.Status504GatewayTimeout, "Sent, but the printer did not confirm it. Look at the printer before trying again."),
        _ => new(StatusCodes.Status503ServiceUnavailable, "No live connection to printer."),
    };
}
