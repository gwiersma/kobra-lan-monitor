using System.Text.Json;

namespace Kobracharmer;

/// <summary>
/// Leaves out objects of the running print, for when one comes loose and the rest is fine. The printer only
/// tells which ones it skips, so the objects themselves come from the G-code that the queue kept.
/// Commands as Anycubic Slicer Next's workbench (2.0.0.7) sends them: skip/query_obj with the print's number,
/// and skip/start with every object to leave out, those from before included.
/// </summary>
internal sealed class ObjectSkipping(MqttMonitorService mqtt, PrinterState state, PrintQueueService queue)
{
    public record Item(string Name, string Label, IReadOnlyList<float[]> Outline, bool Skipped);
    /// <param name="Print">Which print this is about; skipping needs it back, so it can never hit another print.</param>
    public record View(string? Print, PrintBed? Bed, IReadOnlyList<Item> Objects);
    public record Outcome(int Status, string? Error);

    private readonly SemaphoreSlim _lock = new(1, 1);
    internal TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(10);

    private static bool CanSkip(string? printerState) =>
        PrinterStates.IsBusy(printerState) && printerState?.ToLowerInvariant() is not ("stopping" or "downloading" or "checking" or "updating");

    /// <summary>The objects of the running print; none when the app doesn't have its G-code.</summary>
    public async Task<View> ViewAsync(CancellationToken ct)
    {
        if (Current() is not { } print) return new(null, null, []);
        // One object is the whole print: that is what Stop is for.
        if (print.Objects.Count < 2) return new(print.TaskId, print.Bed, []);
        var skipped = await SkippedAsync(print.TaskId, ct) ?? [];
        return new(print.TaskId, print.Bed, Items(print.Objects, skipped));
    }

    public async Task<Outcome> SkipAsync(string? taskId, IReadOnlyList<string>? names, CancellationToken ct)
    {
        if (names is not { Count: > 0 }) return new(StatusCodes.Status400BadRequest, "Choose at least one object.");
        await _lock.WaitAsync(ct);
        try
        {
            if (Current() is not { } print || print.TaskId != taskId)
                return new(StatusCodes.Status409Conflict, "Another print is running now. Open this again.");
            if (names.Any(name => print.Objects.All(item => item.Name != name)))
                return new(StatusCodes.Status400BadRequest, "This object is not in the running print.");
            // Without the current list, objects that are skipped already would come back.
            if (await SkippedAsync(print.TaskId, ct) is not { } already)
                return new(StatusCodes.Status504GatewayTimeout, "The printer does not tell which objects it skips. Nothing was changed.");
            var all = already.Union(names, StringComparer.OrdinalIgnoreCase).ToArray();
            if (print.Objects.All(item => all.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
                return new(StatusCodes.Status400BadRequest, "That is everything that is left. Stop the print instead.");

            var reply = await mqtt.SendGenericQueryAsync("skip", "start", new { objects_skip_parts = all }, ct);
            if (reply is { } answer && PrintStartRefusal.Text(answer, "state") == "failed")
                return new(StatusCodes.Status409Conflict, "The printer refused to skip this object.");
            var deadline = DateTimeOffset.UtcNow + Timeout;
            do
            {
                if (await SkippedAsync(print.TaskId, ct) is { } now && names.All(name => now.Contains(name)))
                    return new(StatusCodes.Status200OK, null);
                await Task.Delay(500, ct);
            } while (DateTimeOffset.UtcNow < deadline);
            return new(StatusCodes.Status504GatewayTimeout, "Sent, but the printer did not confirm that it skips the object. Watch the print.");
        }
        finally { _lock.Release(); }
    }

    private (string TaskId, IReadOnlyList<GcodeObject> Objects, PrintBed? Bed)? Current()
    {
        if (state.ConnectionStatus != "connected" || !CanSkip(state.State) || state.TaskId is not { } taskId) return null;
        return queue.ObjectsOf(state.Filename) is var (objects, bed) ? (taskId, objects, bed) : null;
    }

    private static Item[] Items(IReadOnlyList<GcodeObject> objects, HashSet<string> skipped)
    {
        var several = objects.GroupBy(item => item.Label).Where(group => group.Count() > 1).ToDictionary(group => group.Key, _ => 0);
        return objects.Select(item => new Item(item.Name,
            several.ContainsKey(item.Label) ? $"{item.Label} ({++several[item.Label]})" : item.Label,
            item.Outline, skipped.Contains(item.Name))).ToArray();
    }

    // Null when the printer gives no usable answer.
    private async Task<HashSet<string>?> SkippedAsync(string taskId, CancellationToken ct)
    {
        if (await mqtt.SendGenericQueryAsync("skip", "query_obj", new { taskid = taskId }, ct) is not { ValueKind: JsonValueKind.Object } reply
            || !reply.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("objects_skip_parts", out var parts) || parts.ValueKind != JsonValueKind.Array) return null;
        return parts.EnumerateArray().Where(part => part.ValueKind == JsonValueKind.String).Select(part => part.GetString()!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}
