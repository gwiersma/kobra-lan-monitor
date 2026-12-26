using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kobracharmer;

internal sealed record SlicerPrinterModel(string Host, string Id, string Name);

public class PrinterState
{
    public string ConnectionStatus { get; set; } = "connecting"; // connecting | connected | disconnected | error
    public string? Error { get; set; }
    public string? State { get; set; } // e.g. printing, paused, idle, done, failed
    public int? Progress { get; set; } // 0-100
    public int? CurrLayer { get; set; }
    public int? TotalLayers { get; set; }
    public int? RemainTimeSeconds { get; set; }
    public int? ElapsedTimeSeconds { get; set; }
    public string? Filename { get; set; }
    public int? NozzleTemp { get; set; }
    public int? NozzleTargetTemp { get; set; }
    public int? BedTemp { get; set; }
    public int? BedTargetTemp { get; set; }
    public int? FanSpeedPct { get; set; }
    public int? AuxFanSpeedPct { get; private set; }
    /// <summary>The chamber fan as the printer counts it: a percentage on an S1 Max, else a level from 0 to 3.</summary>
    public int? BoxFanLevel { get; private set; }
    private bool _boxFanInPercent;
    private static readonly int[] BoxFanLevels = [0, 25, 50, 100];

    public int? BoxFanSpeedPct => BoxFanLevel is not { } level ? null
        : _boxFanInPercent ? level : BoxFanLevels[Math.Clamp(level, 0, BoxFanLevels.Length - 1)];

    /// <summary>A percentage in the printer's own count. The steps are Slicer Next's.</summary>
    internal int BoxFanValue(int percent) => _boxFanInPercent ? percent : Math.Min(3, (int)Math.Round(percent / 25.0));

    // A printer without a fan leaves it out or reports -1. A level above 3 can only be a percentage.
    private void ReadFans(JsonElement source)
    {
        if (ReadInt(source, "fan_speed_pct") is int fan and >= 0) FanSpeedPct = fan;
        if (ReadInt(source, "aux_fan_speed_pct") is int aux and >= 0) AuxFanSpeedPct = aux;
        if (ReadInt(source, "box_fan_level") is not (int box and >= 0)) return;
        BoxFanLevel = box;
        if (box >= BoxFanLevels.Length) _boxFanInPercent = true;
    }

    public bool? LightOn { get; set; }
    public int? LightBrightness { get; set; }
    public int? LightType { get; set; }
    public int? PrintSpeedMode { get; set; }
    public string? PrinterVersion { get; set; }
    public string? AceProVersion => _aceBoxes.FirstOrDefault()?.Version;
    public IReadOnlyList<AceBox> AceBoxes { get { lock (_lock) return _aceBoxes; } }

    internal SlicerPrinterModel? SlicerPrinterModel { get; set; }

    private IReadOnlyList<AceBox> _aceBoxes = [];

    // Per drying ACE unit: the last known time left, and when that was. Reported is the printer's own
    // remain_time, or null when the countdown runs from the start of the cycle.
    private readonly Dictionary<int, (int? Reported, int Minutes, DateTimeOffset At)> _dryingLeft = [];

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // The real OTA check-for-updates exchange (confirmed 13/09/2026 via Rinkhals' own working
    // check_updates.py, github.com/jbatonnet/Rinkhals): gkapi auto-publishes reportVersion on
    // every cloud connect, and the server's actual answer arrives asynchronously on a plain
    // "ota" topic (no "/report" suffix) -- there is no synchronous query/response command to
    // call, so this is populated passively whenever such a message is overheard, never by an
    // active request. The real field shape of a genuine "update available" reply is unconfirmed
    // (Rinkhals' own reference script doesn't interpret it either, just surfaces it raw), so this
    // stays a raw JsonElement rather than typed fields until a real one is actually observed.

    public DateTimeOffset? LastUpdated { get; set; }

    [JsonIgnore]
    public string? FileUploadUrl { get; set; }

    [JsonIgnore]
    public Dictionary<string, JsonElement> RawByTopic { get; } = new();

    public Dictionary<string, JsonElement> Raw => RawByTopic;

    /// <summary>
    /// The file of a print task the printer still holds while it says it is free itself, or null. The
    /// printer may refuse every new print because of it (code 10101), until it is turned off and on.
    /// </summary>
    [JsonIgnore]
    public string? StuckTask { get; private set; }

    // A stopped print can also stay "printing" forever: on an S1 Max (23/12/2026) the printer said free,
    // with every heater off, while the project still said printing at 2%. Unlike preheating this needs a
    // few reports in a row without any progress, so a print that is just starting or ending is never
    // taken for a stopped one.
    internal const int StoppedPrintReports = 5;
    internal static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    // Once the printer says "stopping" it has the command; finishing took an S1 Max 78 s (23/12/2026).
    internal static readonly TimeSpan StoppingTimeout = TimeSpan.FromMinutes(3);
    // Busy states where a real print may well have its heaters off; only a leftover after our own stop.
    private static readonly HashSet<string> LeftoverOnlyAfterStop = new(StringComparer.OrdinalIgnoreCase)
        { "paused", "pausing", "resuming", "downloading", "updating" };
    private int _leftoverReports;
    private (string? File, int? Progress, int? Layer, int? Elapsed) _leftoverPrint;
    private DateTimeOffset? _stopRequestedAt;

    /// <summary>
    /// The printer's number for the current print ("task_id" in the project, "taskid" in print reports),
    /// or null while it isn't known. Prints started over the LAN have negative numbers, e.g. -72.
    /// </summary>
    [JsonIgnore]
    public string? TaskId { get; private set; }

    private static string? ReadTaskId(JsonElement data, string name)
    {
        if (!data.TryGetProperty(name, out var value) || value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return null;
        var id = value.ToString().Trim();
        return id is "" or "0" or "-1" ? null : id;
    }

    /// <summary>A stop command went out. It only counts as done once the printer isn't busy any more.</summary>
    internal void StopRequested(DateTimeOffset now)
    {
        lock (_lock)
            if (PrinterStates.IsBusy(State)) _stopRequestedAt = now;
    }

    /// <summary>"waiting" or "unconfirmed" (still busy after 30 s, or after 3 min of "stopping") after a stop, else null.</summary>
    internal string? StopStatusAt(DateTimeOffset now)
    {
        lock (_lock)
        {
            if (_stopRequestedAt is not { } at) return null;
            var stopping = string.Equals(State, "stopping", StringComparison.OrdinalIgnoreCase);
            return now - at > (stopping ? StoppingTimeout : StopTimeout) ? "unconfirmed" : "waiting";
        }
    }

    // What the printer is doing, from its own state and that of its project. The project is more precise
    // while a print runs, but it can outlive the print; then the printer's own state wins.
    private string? ResolveState(string? printerStatus, JsonElement project, string? projectStatus)
    {
        StuckTask = null;
        var hasProject = project.ValueKind == JsonValueKind.Object;
        var claimed = hasProject ? projectStatus ?? State : State;
        var printerFree = printerStatus != null && PrinterStates.PlainIdle.Contains(printerStatus);
        var print = (Filename, Progress, CurrLayer, ElapsedTimeSeconds);
        var unchanged = print == _leftoverPrint;
        _leftoverPrint = print;

        // No "project" at all says nothing about the print; an explicit null says there is none.
        var leftover = printerFree && PrinterStates.IsBusy(claimed) && (hasProject
            ? NozzleTargetTemp == 0 && BedTargetTemp == 0 &&
              (_stopRequestedAt != null || !LeftoverOnlyAfterStop.Contains(claimed!))
            : project.ValueKind == JsonValueKind.Null);
        _leftoverReports = !leftover ? 0 : unchanged ? _leftoverReports + 1 : 1;

        // After a print is stopped during preheating, the project can stay "preheating" (seen live
        // 08/12/2026). With no heater on it is not preheating, so that needs no further reports.
        var stoppedPreheat = leftover && hasProject && string.Equals(claimed, "preheating", StringComparison.OrdinalIgnoreCase);
        if (!stoppedPreheat && _leftoverReports < StoppedPrintReports) return claimed;

        // Still worth a warning: the task can make the printer refuse new prints.
        if (hasProject) StuckTask = string.IsNullOrEmpty(Filename) ? "unknown file" : Filename;
        return printerStatus;
    }

    private readonly Lock _lock = new();
    private DateTimeOffset? _idleForMotionAt;

    internal bool CanMove
    {
        get
        {
            lock (_lock)
                return ConnectionStatus == "connected" &&
                    DateTimeOffset.UtcNow - _idleForMotionAt < TimeSpan.FromSeconds(30);
        }
    }

    internal void InvalidateMotionStatus()
    {
        lock (_lock) _idleForMotionAt = null;
    }

    /// <summary>
    /// Clears everything back to defaults when switching to a different saved printer -- without
    /// this, the dashboard would keep showing the previous printer's status/temps/filename for the
    /// brief window before the new connection's own reports start arriving.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            ConnectionStatus = "connecting";
            _idleForMotionAt = null;
            StuckTask = null;
            TaskId = null;
            _leftoverReports = 0;
            _leftoverPrint = default;
            _stopRequestedAt = null;
            Feed = null;
            Calibration = null;
            CanCalibrate = null;
            Error = null;
            State = null;
            Progress = null;
            CurrLayer = null;
            TotalLayers = null;
            RemainTimeSeconds = null;
            ElapsedTimeSeconds = null;
            Filename = null;
            NozzleTemp = null;
            NozzleTargetTemp = null;
            BedTemp = null;
            BedTargetTemp = null;
            FanSpeedPct = null;
            AuxFanSpeedPct = null;
            BoxFanLevel = null;
            _boxFanInPercent = false;
            LightOn = null;
            LightBrightness = null;
            LightType = null;
            PrintSpeedMode = null;
            _aceBoxes = [];
            _dryingLeft.Clear();
            PrinterVersion = null;
            SlicerPrinterModel = null;
            LastUpdated = null;
            FileUploadUrl = null;
            RawByTopic.Clear();
        }
    }

    public void ApplyMessage(string reportType, JsonElement payload)
    {
        lock (_lock)
        {
            RawByTopic[reportType] = payload.Clone();
            LastUpdated = DateTimeOffset.UtcNow;

            if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            switch (reportType)
            {
                case "info":
                    // "urls.fileUploadurl" carries a per-session upload token needed for remote print --
                    // it's present alongside "project" regardless of whether a print is active.
                    if (data.TryGetProperty("urls", out var urls) && urls.ValueKind == JsonValueKind.Object
                        && urls.TryGetProperty("fileUploadurl", out var fu) && fu.ValueKind == JsonValueKind.String)
                    {
                        FileUploadUrl = fu.GetString();
                    }

                    // Current firmware version, top-level on the info report per the documented Kobra 3
                    // MQTT command reference (rvanderp3/kobra-connect) -- not yet live-confirmed on this
                    // printer specifically.
                    if (data.TryGetProperty("version", out var pv) && pv.ValueKind == JsonValueKind.String)
                        PrinterVersion = pv.GetString();
                    if (ReadString(data, "model")?.Contains("S1 Max", StringComparison.OrdinalIgnoreCase) == true)
                        _boxFanInPercent = true;
                    if (data.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Object)
                        CanCalibrate = features.TryGetProperty("calibration_support", out var calibrates) && calibrates.ValueKind == JsonValueKind.True;

                    var printerStatus = ReadString(data, "state");
                    data.TryGetProperty("project", out var project);
                    string? projectStatus = null;
                    if (project.ValueKind != JsonValueKind.Undefined)
                        TaskId = project.ValueKind == JsonValueKind.Object ? ReadTaskId(project, "task_id") ?? ReadTaskId(project, "taskid") : null;
                    if (project.ValueKind == JsonValueKind.Object)
                    {
                        projectStatus = PrinterStates.FixSpelling(ReadString(project, "state"));
                        // Says "updated" for a moment after a new temperature, fan or speed; the print just goes on.
                        if (projectStatus == "updated") projectStatus = PrinterStates.IsBusy(State) ? State : "printing";
                        if (ReadInt(project, "progress") is int progress)
                            Progress = progress;
                        if (ReadInt(project, "curr_layer") is int currLayer)
                            CurrLayer = currLayer;
                        if (ReadInt(project, "total_layers") is int totalLayers)
                            TotalLayers = totalLayers;
                        // remain_time (and print_time) from the printer are in MINUTES, not seconds --
                        // confirmed against Slicer Next's own displayed remaining time (2h10m vs a raw
                        // value of 134, which only lines up as minutes: ~192min total - 54min elapsed =~138).
                        if (ReadInt(project, "remain_time") is int remainMinutes)
                            RemainTimeSeconds = remainMinutes * 60;
                        // print_time is the printer's own live elapsed-time counter, same minutes unit as
                        // remain_time -- confirmed against a real capture (Sheep print: climbed 1/report
                        // cycle from 0 up to 817 as progress went 0% to 100%, remain_time hitting 0 at the
                        // same point). Used to compare real elapsed time against the slicer's own upfront
                        // estimate -- see TODO.md.
                        if (ReadInt(project, "print_time") is int elapsedMinutes)
                            ElapsedTimeSeconds = elapsedMinutes * 60;
                        if (project.TryGetProperty("filename", out var fn) && fn.ValueKind == JsonValueKind.String)
                            Filename = fn.GetString();
                    }

                    // Null in both places when no speed was chosen for this print.
                    if (project.ValueKind == JsonValueKind.Null) PrintSpeedMode = null;
                    else if (HasKey(project, "print_speed_mode") || HasKey(data, "print_speed_mode"))
                        PrintSpeedMode = ReadInt(project, "print_speed_mode") ?? ReadInt(data, "print_speed_mode");

                    // Set once: other threads read State without the lock, so it must never pass through
                    // a value that is corrected right after.
                    State = ResolveState(printerStatus, project, projectStatus);
                    if (StuckTask != null) projectStatus = State;
                    if (!PrinterStates.IsBusy(State)) _stopRequestedAt = null;

                    if (project.ValueKind != JsonValueKind.Undefined)
                    {
                        var idleProject = project.ValueKind == JsonValueKind.Null || PrinterStates.IsIdle(projectStatus);
                        _idleForMotionAt = idleProject && (printerStatus == null || PrinterStates.IsIdle(printerStatus))
                            ? LastUpdated : null;
                    }
                    else if (printerStatus != null)
                        _idleForMotionAt = PrinterStates.PlainIdle.Contains(printerStatus) ? LastUpdated : null;
                    break;

                case "print":
                    // A new print's number is here before it is in the next info report. A refused start has -1.
                    TaskId = ReadTaskId(data, "taskid") ?? TaskId;
                    // The answer to a change of temperature, fan or speed carries the new values.
                    if (ReadString(payload, "action") == "update" && data.TryGetProperty("settings", out var settings))
                    {
                        NozzleTargetTemp = ReadInt(settings, "target_nozzle_temp") ?? NozzleTargetTemp;
                        BedTargetTemp = ReadInt(settings, "target_hotbed_temp") ?? BedTargetTemp;
                        ReadFans(settings);
                        PrintSpeedMode = ReadInt(settings, "print_speed_mode") ?? PrintSpeedMode;
                    }
                    break;

                case "tempature":
                    if (ReadInt(data, "curr_nozzle_temp") is int nozzleTemp)
                        NozzleTemp = nozzleTemp;
                    if (ReadInt(data, "target_nozzle_temp") is int nozzleTarget)
                        NozzleTargetTemp = nozzleTarget;
                    if (ReadInt(data, "curr_hotbed_temp") is int bedTemp)
                        BedTemp = bedTemp;
                    if (ReadInt(data, "target_hotbed_temp") is int bedTarget)
                        BedTargetTemp = bedTarget;
                    break;

                case "fan":
                    ReadFans(data);
                    if (ReadInt(data, "print_speed_mode") is int speedMode)
                        PrintSpeedMode = speedMode;
                    break;

                case "light":
                    if (data.TryGetProperty("lights", out var lights) && lights.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var light in lights.EnumerateArray())
                        {
                            if (ReadInt(light, "type") is int lightType)
                                LightType = lightType;
                            if (ReadInt(light, "status") is int lightStatus)
                                LightOn = lightStatus == 1;
                            if (ReadInt(light, "brightness") is int brightness)
                                LightBrightness = brightness;
                            break; // only one light on this printer so far
                        }
                    }
                    break;

                case "calibration":
                    ReadCalibration(data);
                    break;

                case "multiColorBox":
                    if (data.TryGetProperty("multi_color_box", out var boxes) && boxes.ValueKind == JsonValueKind.Array)
                        ApplyAceReport(boxes, ReadString(payload, "action"));
                    break;
            }
        }
    }

    /// <summary>Fills in the weights the user gave for the spools (SpoolBook).</summary>
    public Func<IReadOnlyList<AceBox>, IReadOnlyList<AceBox>>? Spools { get; set; }

    /// <summary>Shows changed spool weights right away instead of with the next report.</summary>
    public void RefreshSpools()
    {
        lock (_lock) _aceBoxes = Spools?.Invoke(_aceBoxes) ?? _aceBoxes;
    }

    /// <summary>The last filament loading or unloading, by whoever started it.</summary>
    [JsonIgnore]
    public FilamentFeed? Feed { get; private set; }

    [JsonIgnore]
    public CalibrationProgress? Calibration { get; private set; }

    /// <summary>Whether the printer says it can be calibrated over the network; null until it told. An S1 Max
    /// (firmware 2.7.2.6) doesn't list it, and silently ignores the command.</summary>
    [JsonIgnore]
    public bool? CanCalibrate { get; private set; }

    private static bool IsRunning(FilamentFeed? feed, CalibrationProgress? calibration) =>
        feed?.IsActive(DateTimeOffset.UtcNow) == true || calibration?.IsActive(DateTimeOffset.UtcNow) == true;

    /// <summary>The printer loads or unloads filament, or calibrates: not the moment to start something else.</summary>
    internal bool ChoreRunning => IsRunning(Feed, Calibration);

    private void ReadFeed(int box, JsonElement feed)
    {
        if (ReadInt(feed, "type") is not (int type and >= 1 and <= 4) || ReadInt(feed, "current_status") is not int status) return;
        // While it unloads, an S1 Max soon reports slot -1 instead of the slot it is busy with.
        var slot = ReadInt(feed, "slot_index") ?? -1;
        if (slot < 0 && Feed is { } busy && (busy.Box, busy.Type) == (box, type)) slot = busy.Slot;
        var read = new FilamentFeed(box, slot, type, status, ReadInt(feed, "code"), Clock.GetUtcNow());
        // The same status again keeps its time, so a leftover is recognised by its age.
        if (Feed is not { } known || read with { Since = known.Since } != known) Feed = read;
    }

    private void ReadCalibration(JsonElement data)
    {
        if (ReadString(data, "status") is not { } status) return;
        var list = data.TryGetProperty("results", out var results) ? results : data.TryGetProperty("result", out results) ? results : default;
        Calibration = new(status, ReadString(data, "current_item"), ReadInt(data, "remain_time_s"),
            list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(item => new CalibrationResult(ReadString(item, "item") ?? "", ReadString(item, "state") ?? "",
                    ReadString(item, "error_msg"))).ToArray() : [], Clock.GetUtcNow());
    }

    // getInfo lists every attached box. Command reports can describe only the targeted unit.
    private void ApplyAceReport(JsonElement boxes, string? action)
    {
        var complete = action == "getInfo" || action == null && boxes.GetArrayLength() == 0;
        var known = _aceBoxes.ToDictionary(box => box.Id);
        var updated = complete ? new Dictionary<int, AceBox>() : known;
        foreach (var box in boxes.EnumerateArray())
        {
            if (box.ValueKind != JsonValueKind.Object) continue;
            var id = ReadInt(box, "id");
            if (id == null && !box.TryGetProperty("id", out _) && boxes.GetArrayLength() == 1 && known.Count <= 1)
                id = _aceBoxes.FirstOrDefault()?.Id ?? 0;
            // Negative IDs can appear as placeholders for units that are not fitted.
            if (id is null or < 0) continue;
            if (!complete && action is not (null or "report" or "auto") && !known.ContainsKey(id.Value))
                continue;

            var previous = complete ? null : known.GetValueOrDefault(id.Value);
            if (box.TryGetProperty("feed_status", out var feed)) ReadFeed(id.Value, feed);
            var drying = box.TryGetProperty("drying_status", out var dryingStatus)
                && dryingStatus.ValueKind == JsonValueKind.Object;
            var running = drying ? ReadInt(dryingStatus, "status") : null;
            var dryingOn = running.HasValue ? running.Value != 0 : previous?.DryingOn;
            var duration = drying && dryingStatus.TryGetProperty("duration", out _)
                ? ReadInt(dryingStatus, "duration") : previous?.DryingDurationMinutes;
            updated[id.Value] = new AceBox(
                id.Value,
                ReadInt(box, "temp") ?? previous?.Temperature,
                ReadInt(box, "loaded_slot") ?? previous?.LoadedSlot,
                box.TryGetProperty("slots", out var slots) && slots.ValueKind == JsonValueKind.Array
                    ? ReadSlots(slots) : previous?.Slots,
                dryingOn,
                (drying ? ReadInt(dryingStatus, "target_temp") : null) ?? previous?.DryingTargetTemp,
                duration,
                ReadString(box, "mcu_version") ?? ReadString(box, "firmware_version") ?? ReadString(box, "version")
                    ?? previous?.Version,
                ReadInt(box, "humidity") is int humidity and >= 0 and <= 100 ? humidity : previous?.Humidity,
                DryingMinutesLeft(id.Value, dryingOn, duration, drying ? ReadInt(dryingStatus, "remain_time") : null,
                    known.GetValueOrDefault(id.Value)),
                ReadInt(box, "auto_feed") is int autoFeed ? autoFeed != 0 : previous?.AutoFeed,
                ReadInt(box, "model_id") ?? previous?.ModelId);
        }
        IReadOnlyList<AceBox> reported = updated.Values.OrderBy(box => box.Id).ToArray();
        _aceBoxes = Spools?.Invoke(reported) ?? reported;
        foreach (var gone in _dryingLeft.Keys.Where(id => !updated.ContainsKey(id)).ToArray()) _dryingLeft.Remove(gone);
    }

    /// <summary>
    /// The drying time left. The printer's own remain_time wins whenever it changes; in between, or when
    /// the printer sends none, it counts down here. A cycle can start anywhere (this app, the printer's
    /// screen), so its start is read from the reports. Null when the app didn't see the cycle start and
    /// the printer doesn't say how long is left.
    /// </summary>
    private int? DryingMinutesLeft(int id, bool? on, int? duration, int? reported, AceBox? before)
    {
        if (on != true)
        {
            _dryingLeft.Remove(id);
            return null;
        }
        var now = Clock.GetUtcNow();
        var started = before?.DryingOn == false;
        var changed = before?.DryingOn == true && before.DryingDurationMinutes != duration;
        if (reported is > 0)
        {
            if (started || !_dryingLeft.TryGetValue(id, out var last) || last.Reported != reported)
                _dryingLeft[id] = (reported, reported.Value, now);
        }
        else if ((started || changed) && duration is > 0)
            _dryingLeft[id] = (null, duration.Value, now);

        return _dryingLeft.TryGetValue(id, out var left)
            ? Math.Max(0, left.Minutes - (int)(now - left.At).TotalMinutes) : null;
    }

    private static List<FilamentSlot> ReadSlots(JsonElement slots)
    {
        var result = new List<FilamentSlot>();
        foreach (var slot in slots.EnumerateArray())
        {
            if (slot.ValueKind != JsonValueKind.Object || ReadInt(slot, "index") is not int index || index < 0)
                continue;
            var colorHex = "#888888";
            if (slot.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.Array
                && color.GetArrayLength() >= 3 && color[0].ValueKind == JsonValueKind.Number
                && color[1].ValueKind == JsonValueKind.Number && color[2].ValueKind == JsonValueKind.Number
                && color[0].TryGetByte(out var red) && color[1].TryGetByte(out var green) && color[2].TryGetByte(out var blue))
                colorHex = $"#{red:X2}{green:X2}{blue:X2}";
            // A spool the printer has no amount for reports consumables_percent 0 with an empty "sku" (#83):
            // that means unknown, not empty. The S1 Max with ACE 2 Pro leaves "sku" empty for RFID spools too
            // and still reports their percentage (88 in a live capture), so only a 0 is distrusted.
            var untracked = ReadString(slot, "sku") is "";
            var remaining = ReadInt(slot, "consumables_percent") is int percent and >= 0 and <= 100
                && (percent > 0 || !untracked) ? percent
                : ReadInt(slot, "weight") is int weight and >= 0 and <= 100 ? weight : (int?)null;
            result.Add(new FilamentSlot(index, ReadString(slot, "type") ?? "", colorHex, ReadInt(slot, "status"), remaining)
                { EditStatus = ReadInt(slot, "edit_status") });
        }
        return result;
    }

    private static bool HasKey(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out _);

    private static int? ReadInt(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var number) ? number : null;

    private static string? ReadString(JsonElement source, string key) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public int? ResolveAceBoxId(int? requestedId)
    {
        lock (_lock)
        {
            if (requestedId == null) return _aceBoxes.FirstOrDefault()?.Id ?? 0;
            return _aceBoxes.Any(box => box.Id == requestedId) ? requestedId : null;
        }
    }

    public PrinterStateSnapshot Snapshot()
    {
        lock (_lock)
        {
            var primaryAce = _aceBoxes.FirstOrDefault();
            return new PrinterStateSnapshot(
                ConnectionStatus, Error, State, Progress, CurrLayer, TotalLayers,
                RemainTimeSeconds, ElapsedTimeSeconds, Filename, NozzleTemp, NozzleTargetTemp, BedTemp, BedTargetTemp,
                FanSpeedPct, LightOn, LightBrightness, LightType, PrintSpeedMode, primaryAce?.Slots, primaryAce?.Temperature, primaryAce?.LoadedSlot,
                primaryAce?.DryingOn, primaryAce?.DryingTargetTemp, primaryAce?.DryingDurationMinutes,
                PrinterVersion, primaryAce?.Version,
                LastUpdated, RawByTopic.ToDictionary(kv => kv.Key, kv => kv.Value), _aceBoxes)
                { CanMove = CanMove, AuxFanSpeedPct = AuxFanSpeedPct, BoxFanSpeedPct = BoxFanSpeedPct, StopStatus = StopStatusAt(DateTimeOffset.UtcNow),
                    Feed = Feed is { } feed && (feed.IsActive(DateTimeOffset.UtcNow) || DateTimeOffset.UtcNow - feed.Since < TimeSpan.FromMinutes(1)) ? feed : null,
                    Calibration = Calibration, CanCalibrate = CanCalibrate };
        }
    }
}

public record PrinterStateSnapshot(
    string ConnectionStatus,
    string? Error,
    string? State,
    int? Progress,
    int? CurrLayer,
    int? TotalLayers,
    int? RemainTimeSeconds,
    int? ElapsedTimeSeconds,
    string? Filename,
    int? NozzleTemp,
    int? NozzleTargetTemp,
    int? BedTemp,
    int? BedTargetTemp,
    int? FanSpeedPct,
    bool? LightOn,
    int? LightBrightness,
    int? LightType,
    int? PrintSpeedMode,
    List<FilamentSlot>? FilamentSlots,
    int? BoxTemp,
    int? LoadedSlot,
    bool? DryingOn,
    int? DryingTargetTemp,
    int? DryingDurationMinutes,
    string? PrinterVersion,
    string? AceProVersion,
    DateTimeOffset? LastUpdated,
    Dictionary<string, JsonElement> Raw,
    IReadOnlyList<AceBox> AceBoxes)
{
    public bool CanMove { get; init; }
    /// <summary>Null when the printer has no such fan.</summary>
    public int? AuxFanSpeedPct { get; init; }
    public int? BoxFanSpeedPct { get; init; }

    /// <summary>Filament being loaded or unloaded, and for a minute how that ended.</summary>
    public FilamentFeed? Feed { get; init; }
    public CalibrationProgress? Calibration { get; init; }
    public bool? CanCalibrate { get; init; }

    /// <summary>After a stop from this app: "waiting", or "unconfirmed" when that takes too long.</summary>
    public string? StopStatus { get; init; }
    /// <summary>The state in readable words, for the dashboard.</summary>
    public string? StateLabel => PrinterStates.Label(State);
    public string StateTone => PrinterStates.Tone(State);
}

// Status 5 means loaded and ready (community captures: Rinkhals, Kobralink, kobracontrol).
/// <param name="RemainingPercent">Filament left on the spool, 0–100, when the ACE reports it (#58): from
/// "consumables_percent", or "weight" when that is 0–100 (Kobralink reads weight as a percentage,
/// kobracontrol as grams; neither is verified on an ACE).</param>
public record FilamentSlot(int Index, string Type, string ColorHex, int? Status = null, int? RemainingPercent = null)
{
    public const int Ready = 5;
    /// <summary>False only when the printer reports a status other than ready.</summary>
    public bool Usable => Status is null or Ready;
    /// <summary>Where type and colour come from: 0 read from a tag, 1 entered by hand, 2 the slot is empty.</summary>
    public int? EditStatus { get; init; }
    public bool FromTag => EditStatus == 0 && !IsEmpty;
    public bool IsEmpty => EditStatus == 2 || string.IsNullOrWhiteSpace(Type);
    /// <summary>Filament on this spool when full: 1 kg unless the user said otherwise.</summary>
    public int SpoolGrams { get; init; } = AceMapping.SpoolGrams;
    /// <summary>What the user says is left on a spool the printer has no amount for, minus later prints.</summary>
    public double? LeftGrams { get; init; }
    /// <summary>An estimate: the reported share of a full spool, or what the user entered.</summary>
    public int? RemainingGrams => RemainingPercent * SpoolGrams / 100 ?? (LeftGrams is double left ? (int)Math.Round(left) : null);
}


public record AceBox(
    int Id,
    int? Temperature,
    int? LoadedSlot,
    List<FilamentSlot>? Slots,
    bool? DryingOn,
    int? DryingTargetTemp,
    int? DryingDurationMinutes,
    string? Version,
    /// <summary>Relative humidity inside the unit in %, as the ACE reports it (#87).</summary>
    int? Humidity = null,
    /// <summary>Drying time left in minutes: "drying_status.remain_time" (same unit as "duration"), counted down in between.</summary>
    int? DryingRemainingMinutes = null,
    /// <summary>Run-out refill: the ACE switches to a matching spool when one runs out ("auto_feed").</summary>
    bool? AutoFeed = null,
    int? ModelId = null)
{
    // The box ID identifies its position; model_id 40002 identifies the ACE 2 Pro.
    public int MaxDryingTemp => ModelId == 40002 ? DryingPresets.Ace2ProMaxTemp : DryingPresets.AceProMaxTemp;

    /// <summary>The drying preset for the materials loaded in this unit (#80), or null.</summary>
    public string? SuggestedDryingPreset => DryingPresets.Suggest(Slots?.Select(s => (string?)s.Type) ?? [], MaxDryingTemp)?.Id;
}
