using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kobracharmer;

[JsonConverter(typeof(JsonStringEnumConverter<QueueJobStatus>))]
public enum QueueJobStatus
{
    Held,       // in the queue but never started automatically until released (slicer "Upload")
    Queued,     // waiting for its turn
    Uploading,  // being sent to the printer's storage
    Starting,   // start command sent, waiting for the printer to report a busy state
    Printing,   // printer confirmed it's busy with this job
    Completed,
    Failed,
}

public class QueueJob
{
    public required string Id { get; init; }
    public required string PrinterId { get; init; }
    public required string FileName { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset AddedAt { get; init; }
    public QueueJobStatus Status { get; set; } = QueueJobStatus.Queued;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }

    // How many times to print this job, and how many of those are done. Each copy needs its own
    // "plate is clear" confirmation, like any other print.
    public int Copies { get; set; } = 1;
    public int CopiesDone { get; set; }

    // What the slicer wrote in the G-code (time, filament, ...), read once when the job is added.
    public GcodeMetadata? Metadata { get; set; }

    // Which ACE slot feeds each filament of the G-code (#25). Null: use the suggestion for multi-colour
    // G-code, and send no mapping for single-colour G-code (as before).
    public List<SlotAssignment>? SlotMapping { get; set; }

    /// <summary>Print-start options for this job (#57); unset ones come from the printer's defaults.</summary>
    public PrintStartOptions? StartOptions { get; set; }

    /// <summary>ACE units that still need to start drying when this copy reaches printing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? PendingDryingBoxes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PrePrintDryingCycle? PrePrintDrying { get; set; }

    /// <summary>The user wants this copy printed although the spool looks too short for it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LowFilamentAccepted { get; set; }

    [JsonIgnore]
    public bool IsPending => Status is QueueJobStatus.Queued or QueueJobStatus.Held;

    [JsonIgnore]
    public bool IsActive => Status is QueueJobStatus.Uploading or QueueJobStatus.Starting or QueueJobStatus.Printing;

    [JsonIgnore]
    public bool IsFinished => Status is QueueJobStatus.Completed or QueueJobStatus.Failed;
}

public record PrePrintDryingBox(int Id, int Temperature, int Minutes, bool Started = false);

public record PrePrintDryingCycle(DateTimeOffset RequestedAt, PrePrintDryingBox[] Boxes, bool Complete = false);

/// <summary>
/// The printer's own state strings aren't documented. These sets are what's been seen in real
/// captures and in the community references (rvanderp3/kobra-connect, ha-anycubic-kobra-x-lan).
/// The queue only ever starts a print from a state it positively knows is idle -- an unknown state
/// blocks the queue (and is logged) rather than risking a start on a busy printer.
/// </summary>
public static class PrinterStates
{
    public static readonly HashSet<string> Busy = new(StringComparer.OrdinalIgnoreCase)
    {
        "printing", "paused", "pausing", "resuming", "stopping", "preheating", "downloading",
        "checking", "busy", "auto_leveling", "leveling", "updating",
        // The steps of a print as Anycubic Slicer Next (2.0.0.7) lists them. "nozzle_purging" was seen live
        // (23/12/2026). Its "drying" is left out: that may also be the ACE drying without a print.
        "slicing", "vibrating", "flow_calibrating", "fod", "waiting", "hotbed_heating", "hotbed_cooling",
        "hotbed_cooling_off", "nozzle_heating", "nozzle_cooling", "nozzle_cooling_off", "ace_filament_feeding",
        "extfilbox_filament_feeding", "filament_cutting", "ace_filament_unfeeding", "extfilbox_filament_unfeeding",
        "nozzle_purging", "auto_refill", "frequency_sweeping", "nozzle_wiping", "z_offset_calibrating",
    };

    // Only where the printer's own word doesn't read well with the underscores taken out.
    private static readonly Dictionary<string, string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["free"] = "Ready", ["idle"] = "Ready", ["standby"] = "Ready",
        ["finish"] = "Finished", ["done"] = "Finished", ["complete"] = "Finished", ["completed"] = "Finished",
        ["stoped"] = "Stopped", ["canceled"] = "Cancelled",
        ["checking"] = "Checking file", ["leveling"] = "Auto leveling",
        ["vibrating"] = "Vibration compensation", ["frequency_sweeping"] = "Vibration compensation",
        ["flow_calibrating"] = "Calibrating flow", ["z_offset_calibrating"] = "Calibrating Z offset",
        ["fod"] = "Checking for objects", ["waiting"] = "Waiting for confirmation",
        ["drying"] = "Drying filament",
        ["hotbed_heating"] = "Heating bed", ["hotbed_cooling"] = "Cooling bed", ["hotbed_cooling_off"] = "Cooling bed",
        ["nozzle_heating"] = "Heating nozzle", ["nozzle_cooling"] = "Cooling nozzle", ["nozzle_cooling_off"] = "Cooling nozzle",
        ["nozzle_purging"] = "Purging nozzle", ["nozzle_wiping"] = "Wiping nozzle",
        ["ace_filament_feeding"] = "Loading filament", ["extfilbox_filament_feeding"] = "Loading filament",
        ["ace_filament_unfeeding"] = "Unloading filament", ["extfilbox_filament_unfeeding"] = "Unloading filament",
        ["filament_cutting"] = "Cutting filament", ["auto_refill"] = "Switching to refill spool",
    };

    /// <summary>Which colour the state gets: "printing", "step", "attention", "good", "bad" or "none".</summary>
    public static string Tone(string? state) => state?.ToLowerInvariant() switch
    {
        null => "none",
        "printing" => "printing",
        "paused" or "pausing" or "resuming" or "stopping" or "waiting" => "attention",
        "failed" => "bad",
        "drying" => "step",
        var s when PlainIdle.Contains(s) || FinishedOk.Contains(s) => "good",
        var s when IsBusy(s) => "step",
        _ => "none",
    };

    /// <summary>The state as people read it. The API and Home Assistant keep the printer's own word.</summary>
    public static string? Label(string? state)
    {
        if (string.IsNullOrWhiteSpace(state)) return null;
        if (Labels.TryGetValue(state, out var label)) return label;
        var words = state.Trim().Replace('_', ' ').ToLowerInvariant();
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    public static readonly HashSet<string> FinishedOk = new(StringComparer.OrdinalIgnoreCase)
    {
        "finished", "finish", "done", "complete", "completed",
    };

    public static readonly HashSet<string> FinishedFailed = new(StringComparer.OrdinalIgnoreCase)
    {
        "failed", "stoped", "stopped", "canceled", "cancelled",
    };

    public static readonly HashSet<string> PlainIdle = new(StringComparer.OrdinalIgnoreCase)
    {
        "free", "idle", "ready", "standby",
    };

    /// <summary>The firmware spells it "stoped"; the rest of the app and its users see "stopped".</summary>
    public static string? FixSpelling(string? state) =>
        string.Equals(state, "stoped", StringComparison.OrdinalIgnoreCase) ? "stopped" : state;

    public static bool IsBusy(string? state) => state != null && Busy.Contains(state);

    public static bool IsIdle(string? state) =>
        state != null && (PlainIdle.Contains(state) || FinishedOk.Contains(state) || FinishedFailed.Contains(state));

    public static bool IsKnown(string? state) => IsBusy(state) || IsIdle(state);
}

/// <summary>What the printer looks like right now, as far as the queue cares.</summary>
public record PrinterObservation(bool Connected, string? State, bool CanUpload);

/// <summary>
/// Pure queue rules: holds the jobs and the per-printer "plate is clear" flag, and decides what
/// should happen next for a given printer observation. No I/O -- the hosted service does the
/// upload/MQTT side effects and persistence, which keeps this part fully unit-testable.
///
/// The one hard rule: a queued job is never started unless the user has confirmed the build plate
/// is clear since the last print started. The flag is in-memory only, so after an app restart it's
/// "not clear" (unknown) until someone confirms it.
/// </summary>
public class PrintQueue
{
    public static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    public const int MaxCopies = 99;

    private readonly List<QueueJob> _jobs;
    private readonly HashSet<string> _plateClear = new();
    private readonly HashSet<string> _paused;
    private readonly Dictionary<string, string?> _lastState = new();
    private readonly Dictionary<string, DateTimeOffset> _plateWaitStarted = new();
    private readonly DateTimeOffset _openedAt = DateTimeOffset.UtcNow;

    public PrintQueue(IEnumerable<QueueJob>? jobs = null, IEnumerable<string>? pausedPrinters = null)
    {
        _jobs = jobs?.ToList() ?? new List<QueueJob>();
        _paused = new HashSet<string>(pausedPrinters ?? []);

        // Anything mid-upload when the app stopped never reached the printer -- back in line.
        // Starting/Printing jobs may well be running on the printer; keep tracking them.
        foreach (var job in _jobs.Where(j => j.Status == QueueJobStatus.Uploading))
            job.Status = QueueJobStatus.Queued;
    }

    public IReadOnlyList<QueueJob> Jobs => _jobs;

    public IReadOnlyList<QueueJob> JobsFor(string printerId) => _jobs.Where(j => j.PrinterId == printerId).ToList();

    public QueueJob? Find(string jobId) => _jobs.FirstOrDefault(j => j.Id == jobId);

    public bool IsPlateClear(string printerId) => _plateClear.Contains(printerId);

    public DateTimeOffset PlateWaitStarted(string printerId) => _plateWaitStarted.GetValueOrDefault(printerId, _openedAt);

    public IReadOnlyCollection<string> PausedPrinters => _paused;

    /// <summary>A paused queue never starts jobs. Set automatically when a job fails.</summary>
    public bool IsPaused(string printerId) => _paused.Contains(printerId);

    public void Pause(string printerId) => _paused.Add(printerId);

    public void Resume(string printerId)
    {
        _paused.Remove(printerId);
        // A waiting job only has an error when the printer refused it (StartRefused): that's dealt with now.
        foreach (var job in _jobs.Where(j => j.PrinterId == printerId && j.IsPending)) job.Error = null;
    }

    /// <summary>
    /// Moves a pending (queued or held) job one place up or down among that printer's pending
    /// jobs. Running and finished jobs keep their place.
    /// </summary>
    public bool Move(string jobId, int direction)
    {
        var job = Find(jobId);
        if (job is not { IsPending: true } || direction is not (-1 or 1)) return false;
        var pending = _jobs.Where(j => j.PrinterId == job.PrinterId && j.IsPending).ToList();
        var pos = pending.IndexOf(job);
        var target = pos + direction;
        if (target < 0 || target >= pending.Count) return false;

        var a = _jobs.IndexOf(job);
        var b = _jobs.IndexOf(pending[target]);
        (_jobs[a], _jobs[b]) = (_jobs[b], _jobs[a]);
        return true;
    }

    public bool SetCopies(string jobId, int copies)
    {
        var job = Find(jobId);
        if (job == null || job.IsFinished || copies < 1 || copies > MaxCopies || copies <= job.CopiesDone) return false;
        job.Copies = copies;
        return true;
    }

    /// <summary>
    /// Puts a finished job back in line. A failed job goes to the front (it's the one that was
    /// up) and keeps its finished copies; a completed job is printed again from scratch, at the end.
    /// </summary>
    public bool Requeue(string jobId)
    {
        var job = Find(jobId);
        if (job is not { IsFinished: true }) return false;

        var wasFailed = job.Status == QueueJobStatus.Failed;
        if (!wasFailed) job.CopiesDone = 0;
        job.Status = QueueJobStatus.Queued;
        job.Error = null;
        job.StartedAt = null;
        job.FinishedAt = null;

        _jobs.Remove(job);
        var firstPending = _jobs.FindIndex(j => j.PrinterId == job.PrinterId && j.IsPending);
        if (wasFailed && firstPending >= 0) _jobs.Insert(firstPending, job);
        else _jobs.Add(job);
        return true;
    }

    public void Add(QueueJob job) => _jobs.Add(job);

    public enum RemoveResult { Removed, NotFound, Active }

    public RemoveResult Remove(string jobId)
    {
        var job = Find(jobId);
        if (job == null) return RemoveResult.NotFound;
        if (job.IsActive) return RemoveResult.Active;
        _jobs.Remove(job);
        return RemoveResult.Removed;
    }

    /// <summary>
    /// Removes every pending (queued or held) job of one printer. Active jobs (uploading, starting,
    /// printing), finished history and other printers' jobs stay. Returns the removed job ids, so
    /// the caller can delete their files.
    /// </summary>
    public IReadOnlyList<string> ClearPending(string printerId)
    {
        var removed = _jobs.Where(j => j.PrinterId == printerId && j.IsPending).Select(j => j.Id).ToList();
        _jobs.RemoveAll(j => removed.Contains(j.Id));
        return removed;
    }

    /// <summary>The user confirms the plate is empty. Refused while the printer is busy.</summary>
    public bool ConfirmPlateClear(string printerId, PrinterObservation printer)
    {
        if (!printer.Connected || PrinterStates.IsBusy(printer.State)) return false;
        _plateClear.Add(printerId);
        return true;
    }

    /// <summary>Moves a held job into line. Returns false if it isn't held.</summary>
    public bool Release(string jobId)
    {
        var job = Find(jobId);
        if (job is not { Status: QueueJobStatus.Held }) return false;
        job.Status = QueueJobStatus.Queued;
        return true;
    }

    public QueueJob? NextQueued(string printerId) =>
        _jobs.FirstOrDefault(j => j.PrinterId == printerId && j.Status == QueueJobStatus.Queued);

    /// <summary>
    /// Feed the latest observation of the active printer. Updates job statuses from the printer's
    /// state and returns the job that should be uploaded and started now, if any (already marked
    /// Uploading). Returns true in <paramref name="changed"/> when anything needs persisting.
    /// </summary>
    public QueueJob? Observe(string printerId, PrinterObservation printer, DateTimeOffset now, out bool changed,
        Func<QueueJob, bool>? readyToUpload = null)
    {
        changed = false;
        var state = printer.State;
        _lastState.TryGetValue(printerId, out var previous);
        _lastState[printerId] = state;

        // Any print starting -- from the queue or from outside it (file browser, slicer) -- means
        // something is on the plate again.
        if (PrinterStates.IsBusy(state) != PrinterStates.IsBusy(previous))
        {
            if (PrinterStates.IsBusy(state)) _plateClear.Remove(printerId);
            _plateWaitStarted[printerId] = now;
        }

        var active = _jobs.FirstOrDefault(j => j.PrinterId == printerId && j.IsActive);
        if (active != null)
        {
            changed |= Track(active, printer, now);
            return null; // one job at a time
        }

        if (_paused.Contains(printerId)) return null;
        if (!printer.Connected || !printer.CanUpload) return null;
        if (!PrinterStates.IsIdle(state)) return null;
        if (!_plateClear.Contains(printerId)) return null;

        var next = NextQueued(printerId);
        if (next == null || readyToUpload?.Invoke(next) == false) return null;

        next.Status = QueueJobStatus.Uploading;
        next.Error = null;
        _plateClear.Remove(printerId); // consumed: the next print needs a fresh confirmation
        _plateWaitStarted[printerId] = now;
        changed = true;
        return next;
    }

    /// <summary>Called by the service after the upload + start command went out.</summary>
    public void MarkStartSent(QueueJob job, DateTimeOffset now)
    {
        job.LowFilamentAccepted = false; // the next copy asks again
        job.PrePrintDrying = null;
        job.Status = QueueJobStatus.Starting;
        job.StartedAt ??= now; // first copy's start, so the duration covers every copy
    }

    /// <summary>Called by the service when the upload or start command failed.</summary>
    public void MarkFailed(QueueJob job, string error, DateTimeOffset now)
    {
        job.PrePrintDrying = null;
        job.Status = QueueJobStatus.Failed;
        job.PendingDryingBoxes = null;
        job.Error = error;
        job.FinishedAt = now;
        // Something went wrong: stop here until the user has looked at it.
        _paused.Add(job.PrinterId);
    }

    /// <summary>
    /// The printer refused the start command. When it still holds an old task the job itself is fine:
    /// it keeps its place in line. Any other refusal fails the job. Either way the queue pauses.
    /// Returns false when the job wasn't waiting for the printer to start.
    /// </summary>
    public bool StartRefused(QueueJob job, PrintStartRefusal refusal, DateTimeOffset now)
    {
        if (job.Status != QueueJobStatus.Starting) return false;
        if (!refusal.IsTaskExists)
        {
            MarkFailed(job, refusal.Describe(), now);
            return true;
        }
        job.Status = QueueJobStatus.Queued;
        job.PendingDryingBoxes = null;
        job.Error = refusal.Describe();
        if (job.CopiesDone == 0) job.StartedAt = null;   // it never started
        _paused.Add(job.PrinterId);
        return true;
    }

    private void MarkCopyCompleted(QueueJob job, DateTimeOffset now)
    {
        job.PendingDryingBoxes = null;
        job.CopiesDone++;
        if (job.CopiesDone < job.Copies)
        {
            job.Status = QueueJobStatus.Queued; // next copy, after the next plate confirmation
            return;
        }
        job.Status = QueueJobStatus.Completed;
        job.FinishedAt = now;
    }

    private bool Track(QueueJob job, PrinterObservation printer, DateTimeOffset now)
    {
        // A dropped connection says nothing about the print itself -- just wait.
        if (!printer.Connected) return false;
        var state = printer.State;

        switch (job.Status)
        {
            case QueueJobStatus.Starting:
                // The printer may still show the previous print's "finished" until the new one
                // begins, so only a busy state counts here -- never a finished one.
                if (PrinterStates.IsBusy(state))
                {
                    job.Status = QueueJobStatus.Printing;
                    return true;
                }
                if (job.StartedAt is { } started && now - started > StartTimeout)
                {
                    MarkFailed(job, "Printer did not start the print", now);
                    return true;
                }
                return false;

            case QueueJobStatus.Printing:
                if (state != null && PrinterStates.FinishedOk.Contains(state))
                {
                    MarkCopyCompleted(job, now);
                    return true;
                }
                if (state != null && PrinterStates.FinishedFailed.Contains(state))
                {
                    MarkFailed(job, state.ToLowerInvariant() switch
                    {
                        "failed" => "The printer reported that the print failed",
                        "canceled" or "cancelled" => "The print was cancelled",
                        _ => "The print was stopped",
                    }, now);
                    return true;
                }
                if (state != null && PrinterStates.PlainIdle.Contains(state))
                {
                    // We never saw how it ended (e.g. the app was down at the time).
                    MarkFailed(job, "The print ended without a result: it was stopped, or the app missed the end", now);
                    return true;
                }
                return false;

            default:
                return false; // Uploading is driven by the service itself
        }
    }
}

public record QueueStorage(long UsedBytes, long? FreeBytes, long? TotalBytes, IReadOnlyDictionary<string, long> Jobs);

/// <summary>Persists the queue as queue.json plus one stored G-code file per job in the data dir.</summary>
public class PrintQueueStore(string dataDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private string QueueFile => Path.Combine(dataDirectory, "queue.json");
    public string FilesDirectory => Path.Combine(dataDirectory, "queue-files");

    public string PathFor(string jobId) => Path.Combine(FilesDirectory, jobId + ".gcode");

    public string ThumbnailPathFor(string jobId) => Path.Combine(FilesDirectory, jobId + ".thumb");
    /// <summary>Simplified moves per layer for the layer viewer (#60), and their index.</summary>
    public string LayersPathFor(string jobId) => Path.Combine(FilesDirectory, jobId + ".layers");
    public string LayerIndexPathFor(string jobId) => Path.Combine(FilesDirectory, jobId + ".layers.json");
    /// <summary>Thumbnail rendered from the toolpath, for G-code without one (#26).</summary>
    public string PreviewPathFor(string jobId, bool multiColour = false) =>
        Path.Combine(FilesDirectory, jobId + (multiColour ? ".preview-colour.png" : ".preview.png"));

    private record QueueFileContent(List<QueueJob> Jobs, List<string> PausedPrinters);

    public (List<QueueJob> Jobs, List<string> PausedPrinters) Load()
    {
        try
        {
            if (!File.Exists(QueueFile)) return (new(), new());
            var json = File.ReadAllText(QueueFile);
            // The first version stored a bare array of jobs.
            if (json.TrimStart().StartsWith('['))
                return (JsonSerializer.Deserialize<List<QueueJob>>(json, JsonOptions) ?? new(), new());
            var content = JsonSerializer.Deserialize<QueueFileContent>(json, JsonOptions);
            return (content?.Jobs ?? new(), content?.PausedPrinters ?? new());
        }
        catch (JsonException)
        {
            // Keep the broken file for inspection instead of silently overwriting it.
            File.Copy(QueueFile, QueueFile + ".broken", overwrite: true);
            return (new(), new());
        }
    }

    public void Save(PrintQueue queue)
    {
        Directory.CreateDirectory(dataDirectory);
        var tmp = QueueFile + ".tmp";
        var content = new QueueFileContent(queue.Jobs.ToList(), queue.PausedPrinters.ToList());
        File.WriteAllText(tmp, JsonSerializer.Serialize(content, JsonOptions));
        File.Move(tmp, QueueFile, overwrite: true);
    }

    /// <summary>The space the stored files take per job (G-code, pictures and layers), and on the disk they are on.</summary>
    public QueueStorage Storage()
    {
        var jobs = new Dictionary<string, long>();
        foreach (var file in new DirectoryInfo(FilesDirectory) is { Exists: true } directory ? directory.EnumerateFiles() : [])
        {
            var id = file.Name.Split('.')[0];
            try { jobs[id] = jobs.GetValueOrDefault(id) + file.Length; }
            catch (FileNotFoundException) { }   // deleted meanwhile
        }
        long? free = null, total = null;
        try
        {
            var disk = new DriveInfo(Path.GetFullPath(dataDirectory));
            (free, total) = (disk.AvailableFreeSpace, disk.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return new QueueStorage(jobs.Values.Sum(), free, total, jobs);
    }

    public void DeleteFile(string jobId)
    {
        foreach (var path in new[] { PathFor(jobId), ThumbnailPathFor(jobId), PreviewPathFor(jobId), PreviewPathFor(jobId, multiColour: true),
                     LayersPathFor(jobId), LayerIndexPathFor(jobId) })
            if (File.Exists(path)) File.Delete(path);
    }
}
