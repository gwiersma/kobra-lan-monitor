using System.Diagnostics;
using System.Text.Json;

namespace Kobracharmer;

/// <summary>The last camera check of a printer's plate.</summary>
public record PlateCheckResult(string Status, double? ChangedPercent, DateTimeOffset CheckedAt, string? Message = null)
{
    public const string Empty = "empty", Object = "object", Unknown = "unknown";
}

/// <summary>A finished calibration: pictures of the empty plate from MinZ to MaxZ.</summary>
public record PlateCalibrationInfo(DateTimeOffset CalibratedAt, double MinZ, double MaxZ, int Count);

/// <summary>A calibration in progress or just finished.</summary>
public record PlateCalibrationStatus(string PrinterId, bool Running, string? Phase, double? Z, int Pictures,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string? Error, string? Note);

/// <summary>
/// Camera check of the build plate (#81). When the plate is confirmed clear it saves a frame of the
/// empty plate as the reference. When the queue then waits for the plate again (a print finished),
/// it takes a new frame and compares it (<see cref="PlateComparison"/>). The result is advice next
/// to the Plate is clear button; only with AutoConfirm on does an empty plate confirm itself (<see cref="PlateWatch"/>).
///
/// Frames come from the same camera as the live stream (the printer's own, or a network camera)
/// through ffmpeg: one JPEG to show, and the same frame as a small greyscale image to compare.
/// Files per printer under data/plate/&lt;printer id&gt;/.
///
/// The printer lowers the plate after a print, by an amount that depends on the print, and the
/// camera sees a plate at another height differently. So each reference also records the plate
/// height (Z) and is kept per height under heights/; a check compares only with a picture taken at
/// the same height. Without one, the check says so instead of reporting an object.
///
/// Calibration (<see cref="PlateCalibration"/>) fills heights/ for the whole travel of the plate in
/// one go, so every check finds a picture at its height.
/// </summary>
public sealed class PlateCheckService(
    AppSettings appSettings,
    PrintQueueService queue,
    MqttMonitorService mqtt,
    PrinterState printerState,
    IConfiguration config,
    ILogger<PlateCheckService> logger) : BackgroundService
{
    public const string ObjectOnBuildPlate = "object_on_build_plate";
    public const string PlateNotConfirmed = "plate_not_confirmed";
    internal const double HeightTolerance = 2.0;
    // A new picture replaces those within half a calibration step, so calibrated heights stay
    // at most one step apart.
    internal const double ReplaceDistance = PlateCalibration.StepMm / 2.0;
    private const int MaxHeights = 500;
    // Skip what the camera buffered before a move: only frames that arrive this long after
    // connecting are used during calibration.
    private const double CalibrationSkipSeconds = 2.0;
    private readonly SemaphoreSlim _capture = new(1, 1);
    private readonly Dictionary<string, PlateCheckResult> _results = new();
    private readonly Lock _lock = new();
    private PlateCalibrationStatus? _calibration;
    private CancellationTokenSource? _calibrationCancel;

    public static string Folder(string printerId) =>
        Path.Combine(AppSettings.DataDirectory, "plate", string.Concat(printerId.Where(char.IsLetterOrDigit)));

    public static string ImagePath(string printerId, string name) => Path.Combine(Folder(printerId), name + ".jpg");

    private static string HeightsFolder(string printerId) => Path.Combine(Folder(printerId), "heights");

    private static string HeightPath(string printerId, double z) => HeightFile(HeightsFolder(printerId), z, ".gray");

    private static string HeightFile(string folder, double z, string extension) =>
        Path.Combine(folder, HeightName(z) + extension);

    private static string HeightName(double z) => FormattableString.Invariant($"z{Math.Round(z * 10):0}");

    /// <summary>The picture of the empty plate at this height (in tenths of a mm), when there is one.</summary>
    public static string? HeightImagePath(string printerId, int tenths)
    {
        var path = HeightFile(HeightsFolder(printerId), tenths / 10.0, ".jpg");
        return File.Exists(path) ? path : null;
    }

    /// <summary>Heights with a picture to show, in mm, lowest first.</summary>
    public static List<double> ImageHeights(string printerId) =>
        StoredHeights(printerId).Where(z => File.Exists(HeightFile(HeightsFolder(printerId), z, ".jpg")))
            .Order().ToList();

    private static string CalibrationPath(string printerId) => Path.Combine(Folder(printerId), "calibration.json");

    private static string ZoneTrackPath(string printerId) => Path.Combine(Folder(printerId), "zones.json");

    /// <summary>The zone followed through the calibrated heights, when it belongs to the zone in
    /// these settings.</summary>
    public PlateZoneTrack? ZoneTrack(string printerId, PlateCheckSettings settings)
    {
        try
        {
            var path = ZoneTrackPath(printerId);
            var track = File.Exists(path) ? JsonSerializer.Deserialize<PlateZoneTrack>(File.ReadAllText(path)) : null;
            return track != null && track.Matches(settings) ? track : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Follows the zone drawn at settings.ZoneZ through every calibrated height and stores
    /// it; without a zone or a height to start from it removes the stored one. Takes a few seconds.</summary>
    public async Task<PlateZoneTrack?> FollowZoneAsync(PrinterProfile printer, PlateCheckSettings settings, CancellationToken ct)
    {
        await _capture.WaitAsync(ct);
        try
        {
            var path = ZoneTrackPath(printer.Id);
            var heights = StoredHeights(printer.Id);
            if (settings.Zone is not { } zone || settings.ZoneZ is not { } zoneZ || heights.Count == 0)
            {
                File.Delete(path);
                return null;
            }
            var track = await Task.Run(() => PlateZoneFollower.Follow(zone, zoneZ, heights, z =>
            {
                try { return File.ReadAllBytes(HeightPath(printer.Id, z)); }
                catch (IOException) { return null; }
            }, PlateComparison.DetailWidth, PlateComparison.DetailHeight), ct);
            Directory.CreateDirectory(Folder(printer.Id));
            var temporary = path + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(track), ct);
            File.Move(temporary, path, overwrite: true);
            logger.LogInformation("Plate zone of {Printer} followed through {Count} heights ({Lost} not matched)",
                printer.Name, track.Heights.Count, track.Lost.Length);
            return track;
        }
        finally
        {
            _capture.Release();
        }
    }

    // The settings to compare with the reference at this height: the zone where the plate is there.
    private PlateCheckSettings SettingsAt(PrinterProfile printer, double? referenceZ)
    {
        var settings = Settings(printer);
        return referenceZ is { } z && ZoneTrack(printer.Id, settings)?.At(z) is { } zone
            ? settings with { Zone = zone }
            : settings;
    }

    /// <summary>The last finished calibration, or null.</summary>
    public PlateCalibrationInfo? CalibrationInfo(string printerId)
    {
        try
        {
            var path = CalibrationPath(printerId);
            return File.Exists(path) ? JsonSerializer.Deserialize<PlateCalibrationInfo>(File.ReadAllText(path)) : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The running or last calibration since the app started, for this printer.</summary>
    public PlateCalibrationStatus? CalibrationStatus(string printerId)
    {
        lock (_lock) return _calibration?.PrinterId == printerId ? _calibration : null;
    }

    public bool Calibrating
    {
        get { lock (_lock) return _calibration is { Running: true }; }
    }

    public PlateCheckSettings Settings(PrinterProfile printer) => (printer.PlateCheck ?? new()).Normalized();

    public bool HasReference(string printerId) => File.Exists(Path.Combine(Folder(printerId), "reference.gray"));

    public DateTimeOffset? ReferenceAt(string printerId)
    {
        var path = Path.Combine(Folder(printerId), "reference.gray");
        return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
    }

    public PlateCheckResult? LastResult(string printerId)
    {
        lock (_lock)
        {
            if (_results.TryGetValue(printerId, out var result)) return result;
            var path = Path.Combine(Folder(printerId), "result.json");
            try { return File.Exists(path) ? JsonSerializer.Deserialize<PlateCheckResult>(File.ReadAllText(path)) : null; }
            catch (JsonException) { return null; }
        }
    }

    public string? QueueBlockReason(PrinterProfile printer, QueueView view)
    {
        if (view.PrinterId != printer.Id || view.PlateClear || !view.PrinterIdle ||
            view.Jobs.Any(job => job.IsActive)) return null;

        var result = Settings(printer).Enabled ? LastResult(printer.Id) : null;
        var referenceAt = result == null ? null : ReferenceAt(printer.Id);
        return BuildPlateBlockReason(result, view.PlateWaitStarted, referenceAt);
    }

    internal static string BuildPlateBlockReason(PlateCheckResult? result, DateTimeOffset? waitingSince,
        DateTimeOffset? referenceAt) =>
        result is { Status: PlateCheckResult.Object } && waitingSince.HasValue && referenceAt.HasValue &&
        result.CheckedAt >= waitingSince.Value && result.CheckedAt >= referenceAt.Value
            ? ObjectOnBuildPlate : PlateNotConfirmed;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        queue.PlateConfirmed += printerId => _ = Task.Run(() => OnPlateConfirmedAsync(printerId));
        return base.StartAsync(cancellationToken);
    }

    // The plate was just confirmed empty: that is the reference to compare the next check with.
    private async Task OnPlateConfirmedAsync(string printerId)
    {
        var printer = appSettings.Printers.FirstOrDefault(p => p.Id == printerId);
        if (printer == null || !Settings(printer).Enabled) return;
        if (Calibrating)
        {
            logger.LogInformation("Plate check: no reference frame while the camera is being calibrated");
            return;
        }
        try { await CaptureReferenceAsync(printer, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Plate check: could not take a reference frame"); }
    }

    /// <summary>Takes a new picture of the empty plate. <paramref name="replaceAll"/> forgets the
    /// pictures at other heights too (the user retook the reference, so the old ones may be wrong).</summary>
    public async Task<bool> CaptureReferenceAsync(PrinterProfile printer, CancellationToken ct, bool replaceAll = false)
    {
        if (Calibrating) return false;
        var frame = await CaptureAsync(printer, "reference", ct, replaceAll);
        if (frame == null) return false;
        logger.LogInformation("Plate check: new reference frame for {Printer} at Z {Z}", printer.Name,
            frame.Value.Z?.ToString("0.#") ?? "unknown");
        return true;
    }

    internal enum ReferenceKind { Main, Height, OtherHeight }

    /// <summary>Which picture of the empty plate to compare with: one taken at the current height,
    /// else the main reference when either height is unknown (older references have none).</summary>
    internal static (ReferenceKind Kind, double? Z) ChooseReference(double? currentZ, double? mainZ, IEnumerable<double> heights)
    {
        if (currentZ is not { } z) return (ReferenceKind.Main, null);
        var nearest = heights.Where(h => Math.Abs(h - z) <= HeightTolerance).OrderBy(h => Math.Abs(h - z)).ToList();
        if (nearest.Count > 0) return (ReferenceKind.Height, nearest[0]);
        if (mainZ is not { } main || Math.Abs(main - z) <= HeightTolerance) return (ReferenceKind.Main, mainZ);
        return (ReferenceKind.OtherHeight, mainZ);
    }

    /// <summary>Takes a frame now and compares it with the reference.</summary>
    public async Task<PlateCheckResult> CheckAsync(PrinterProfile printer, CancellationToken ct)
    {
        var checkedAt = DateTimeOffset.UtcNow;
        if (Calibrating)
            return new(PlateCheckResult.Unknown, null, checkedAt, "The camera is being calibrated.");
        PlateCheckResult result;
        if (!HasReference(printer.Id) && StoredHeights(printer.Id).Count == 0)
            result = new(PlateCheckResult.Unknown, null, checkedAt,
                "No picture of the empty plate yet. It is taken the next time you confirm the plate is clear.");
        else if (await CaptureAsync(printer, "current", ct) is not { } capture)
            result = new(PlateCheckResult.Unknown, null, checkedAt, "The camera gave no picture.");
        else if (capture.OtherHeight || capture.Reference == null)
            result = new(PlateCheckResult.Unknown, null, checkedAt, capture.Z is { } z
                ? FormattableString.Invariant(
                    $"There is no picture of the empty plate at this height (Z {z:0.#} mm). Calibrate the camera, or confirm the plate is clear once at this height; later checks at this height then use that picture.")
                : "There is no picture of the empty plate to compare with.");
        else if (SettingsAt(printer, capture.ReferenceZ) is { Zone.Length: < 3 })
            result = new(PlateCheckResult.Unknown, null, checkedAt, "The detection area is out of the picture at this height.");
        else
        {
            var comparison = PlateComparison.Compare(capture.Reference ?? [], capture.Frame, SettingsAt(printer, capture.ReferenceZ));
            result = comparison.Verdict switch
            {
                PlateVerdict.Empty => new(PlateCheckResult.Empty, comparison.ChangedPercent, checkedAt),
                PlateVerdict.ObjectSeen => new(PlateCheckResult.Object, comparison.ChangedPercent, checkedAt),
                _ => new(PlateCheckResult.Unknown, null, checkedAt, "The picture could not be compared."),
            };
        }

        lock (_lock)
        {
            _results[printer.Id] = result;
            Directory.CreateDirectory(Folder(printer.Id));
            File.WriteAllText(Path.Combine(Folder(printer.Id), "result.json"), JsonSerializer.Serialize(result));
        }
        logger.LogInformation("Plate check for {Printer}: {Status} ({Changed}% changed)", printer.Name, result.Status, result.ChangedPercent);
        return result;
    }

    /// <summary>Starts calibrating in the background; the plate must be empty. An error message
    /// when it cannot start.</summary>
    public string? StartCalibration(PrinterProfile printer)
    {
        if (Calibrating) return "The camera is already being calibrated.";
        if (!printerState.CanMove) return "Calibration needs a connected, idle printer.";
        if (queue.View(includeAceWarnings: false).Jobs.Any(job => job.IsActive))
            return "Not while the queue is starting or running a print.";
        if (mqtt.Moving || !mqtt.MotionLock.Wait(0)) return "Wait for the current movement to finish.";

        var cancel = new CancellationTokenSource();
        lock (_lock)
        {
            _calibrationCancel = cancel;
            _calibration = new(printer.Id, true, "Starting", null, 0, DateTimeOffset.UtcNow, null, null, null);
        }
        _ = Task.Run(async () =>
        {
            try { await CalibrateAsync(printer, cancel.Token); }
            finally
            {
                mqtt.MotionLock.Release();
                cancel.Dispose();
            }
        }, CancellationToken.None);
        return null;
    }

    public bool CancelCalibration(string printerId)
    {
        lock (_lock)
        {
            if (_calibration is not { Running: true } running || running.PrinterId != printerId) return false;
            _calibrationCancel?.Cancel();
            return true;
        }
    }

    private void UpdateCalibration(Func<PlateCalibrationStatus, PlateCalibrationStatus> change)
    {
        lock (_lock)
            if (_calibration != null) _calibration = change(_calibration);
    }

    private async Task CalibrateAsync(PrinterProfile printer, CancellationToken ct)
    {
        var folder = Folder(printer.Id);
        var pictures = Path.Combine(folder, "heights.calibrating");
        var network = UsesNetworkCamera(printer);
        string? error = null, note = null;
        try
        {
            if (Directory.Exists(pictures)) Directory.Delete(pictures, recursive: true);
            Directory.CreateDirectory(pictures);
            if (!network)
            {
                await mqtt.SendVideoCaptureControlAsync(true, ct);
                await Task.Delay(1500, ct);
            }

            logger.LogInformation("Plate check: calibrating the camera of {Printer}", printer.Name);
            var rig = new CalibrationRig(this, mqtt, printerState, printer, pictures, network);
            var calibration = new PlateCalibration(rig, (phase, z, count) =>
                UpdateCalibration(status => status with { Phase = phase, Z = z, Pictures = count }));
            var result = await calibration.RunAsync(ct);

            var heights = StoredHeightsIn(pictures);
            await MakeOverlayAsync(pictures, heights, Path.Combine(folder, "calibration.tmp.jpg"), ct);
            await _capture.WaitAsync(CancellationToken.None);
            try
            {
                var target = HeightsFolder(printer.Id);
                if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
                Directory.Move(pictures, target);
                var overlay = Path.Combine(folder, "calibration.tmp.jpg");
                if (File.Exists(overlay)) File.Move(overlay, Path.Combine(folder, "calibration.jpg"), overwrite: true);
                else File.Delete(Path.Combine(folder, "calibration.jpg"));
                File.WriteAllText(CalibrationPath(printer.Id), JsonSerializer.Serialize(
                    new PlateCalibrationInfo(DateTimeOffset.UtcNow, result.MinZ, result.MaxZ, result.Count)));
            }
            finally
            {
                _capture.Release();
            }
            ResetZone(printer.Id);
            note = result.Returned ? null : FormattableString.Invariant(
                $"The plate could not move back and stays at Z {result.FinalZ:0.#} mm.");
            logger.LogInformation("Plate check: calibrated {Printer} from Z {Min:0.#} to {Max:0.#} mm ({Count} pictures)",
                printer.Name, result.MinZ, result.MaxZ, result.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            error = "Calibration stopped. The plate stays where it is; the earlier pictures are kept.";
        }
        catch (PlateCalibrationException ex)
        {
            error = ex.Message + " The earlier pictures are kept.";
            logger.LogWarning("Plate check: calibration of {Printer} failed: {Error}", printer.Name, ex.Message);
        }
        catch (Exception ex)
        {
            error = "Calibration failed. The earlier pictures are kept.";
            logger.LogWarning(ex, "Plate check: calibration of {Printer} failed", printer.Name);
        }
        finally
        {
            try { if (Directory.Exists(pictures)) Directory.Delete(pictures, recursive: true); }
            catch (IOException) { }
            File.Delete(Path.Combine(folder, "calibration.tmp.jpg"));
            if (!network && CameraStreamHandler.ActiveViewers == 0)
                await mqtt.SendVideoCaptureControlAsync(false, CancellationToken.None);
        }
        UpdateCalibration(status => status with
        {
            Running = false, Phase = error == null ? "Done" : "Stopped", FinishedAt = DateTimeOffset.UtcNow,
            Error = error, Note = note,
        });
    }

    // The camera may have moved: back to the whole picture until the zone is drawn again on the
    // new pictures, so no part of the plate goes unchecked.
    private void ResetZone(string printerId)
    {
        var index = appSettings.Printers.FindIndex(p => p.Id == printerId);
        if (index < 0) return;
        var settings = appSettings.Printers[index].PlateCheck ?? new();
        appSettings.Printers[index] = appSettings.Printers[index] with
        {
            PlateCheck = (settings with { Zone = null, ZoneZ = null, Left = 0, Top = 0, Right = 1, Bottom = 1 }).Normalized(),
        };
        appSettings.Save();
        File.Delete(ZoneTrackPath(printerId));
    }

    // The lowest and the highest plate in one picture, to draw a zone that covers both.
    private async Task MakeOverlayAsync(string pictures, List<double> heights, string output, CancellationToken ct)
    {
        if (heights.Count == 0) return;
        var low = HeightFile(pictures, heights.Min(), ".jpg");
        var high = HeightFile(pictures, heights.Max(), ".jpg");
        if (!await RunFfmpegAsync(["-i", low, "-i", high, "-filter_complex", "[0][1]blend=all_mode=average",
                "-frames:v", "1", "-q:v", "4", "-f", "image2", "-y", output], ct))
            File.Delete(output);
    }

    private sealed class CalibrationRig(PlateCheckService service, MqttMonitorService mqtt, PrinterState printerState,
        PrinterProfile printer, string pictures, bool network)
        : IPlateCalibrationRig
    {
        public Task<double?> QueryZAsync(CancellationToken ct) => service.QueryPlateHeightAsync(ct);

        public async Task<AxisMoveOutcome> MoveZAsync(int moveType, int distanceMm, CancellationToken ct)
        {
            // The printer reports busy for a moment after a move; wait for it to be idle again.
            for (var waited = 0; !printerState.CanMove; waited += 250)
            {
                if (waited >= 20_000) return AxisMoveOutcome.NoReply;
                await Task.Delay(250, ct);
            }
            ct.ThrowIfCancellationRequested();
            var reply = await mqtt.SendAxisMoveAsync(printer.Id, 3, moveType, distanceMm);
            if (reply == null) return AxisMoveOutcome.NoReply;
            return reply.Value.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String &&
                (state.ValueEquals("done") || state.ValueEquals("success"))
                ? AxisMoveOutcome.Done : AxisMoveOutcome.Declined;
        }

        public async Task<bool> CaptureAsync(double z, CancellationToken ct)
        {
            // Started again each time: someone closing the live view switches the camera off.
            if (!network) await mqtt.SendVideoCaptureControlAsync(true, ct);
            await service._capture.WaitAsync(ct);
            try
            {
                return await service.GrabAsync(printer, pictures, HeightName(z), PlateComparison.DetailWidth,
                    PlateComparison.DetailHeight, CalibrationSkipSeconds, ct) != null;
            }
            finally
            {
                service._capture.Release();
            }
        }
    }

    // Checks each time the queue starts waiting for the plate (a print finished, or the app started
    // with the printer idle). PlateWatch says when, and whether an empty plate confirms itself.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        (string PrinterId, DateTimeOffset? Started)? currentWait = null;
        PlateWatch? watch = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var printer = appSettings.ActivePrinter;
                var view = queue.View();
                var waiting = printer != null && view.PrinterConnected && view.PrinterIdle && !view.PlateClear;
                if (!waiting || printer == null)
                {
                    watch = null;
                    currentWait = null;
                    continue;
                }
                var wait = (printer.Id, view.PlateWaitStarted);
                if (currentWait != wait || watch == null)
                {
                    currentWait = wait;
                    watch = new PlateWatch(DateTimeOffset.UtcNow);
                }
                var settings = Settings(printer);
                var jobWaiting = !view.Paused && view.Jobs.Any(job => job.PrinterId == printer.Id && job.Status == QueueJobStatus.Queued);
                if (!settings.Enabled || Calibrating || !watch.Due(DateTimeOffset.UtcNow, settings.AutoConfirm, jobWaiting)) continue;

                PlateCheckResult? result = null;
                bool confirm;
                try { result = await CheckAsync(printer, stoppingToken); }
                finally { confirm = watch.Record(result?.Status ?? PlateCheckResult.Unknown, DateTimeOffset.UtcNow, Settings(printer).AutoConfirm); }
                var latest = queue.View();
                if (confirm && latest.PrinterIdle &&
                    !latest.PlateClear && (latest.PrinterId, latest.PlateWaitStarted) == wait && queue.ConfirmPlateClear())
                    logger.LogInformation("Plate check: the camera sees an empty plate on {Printer}; confirmed automatically", printer.Name);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { logger.LogWarning(ex, "Plate check failed"); }
        }
    }

    /// <summary>Grabs one frame as name.jpg (to show) and name.gray (to compare), with the plate
    /// height. For "current" also the reference to compare with, unless the only one is at another
    /// height. For "reference" it saves the frame for its height too. Null on failure.</summary>
    private async Task<(byte[] Frame, byte[]? Reference, double? Z, double? ReferenceZ, bool OtherHeight)?> CaptureAsync(
        PrinterProfile printer, string name, CancellationToken ct, bool replaceAll = false)
    {
        await _capture.WaitAsync(ct);
        try
        {
            var folder = Folder(printer.Id);
            Directory.CreateDirectory(folder);
            var z = await QueryPlateHeightAsync(ct);
            byte[]? reference = null;
            double? referenceZ = null;
            var otherHeight = false;
            if (name == "current")
            {
                var (kind, chosenZ) = ChooseReference(z, ReadReferenceHeight(folder), StoredHeights(printer.Id));
                referenceZ = chosenZ;
                otherHeight = kind == ReferenceKind.OtherHeight;
                reference = kind switch
                {
                    ReferenceKind.Main => await ReadReferenceAsync(folder, ct),
                    ReferenceKind.Height => await File.ReadAllBytesAsync(HeightPath(printer.Id, chosenZ!.Value), ct),
                    _ => null,
                };
            }
            var legacy = reference?.Length == PlateComparison.Width * PlateComparison.Height;
            var (width, height) = legacy
                ? (PlateComparison.Width, PlateComparison.Height)
                : (PlateComparison.DetailWidth, PlateComparison.DetailHeight);
            var network = UsesNetworkCamera(printer);
            if (!network)
            {
                // The printer's camera serves no frames until its encoder is started (see CameraStreamHandler).
                await mqtt.SendVideoCaptureControlAsync(true, ct);
                await Task.Delay(1500, ct);
            }

            try
            {
                var frame = await GrabAsync(printer, folder, name, width, height, 0, ct);
                if (frame == null) return null;
                if (name == "reference") SaveReferenceHeight(printer.Id, frame, z, replaceAll);
                return (frame, reference, z, referenceZ, otherHeight);
            }
            finally
            {
                // Switch the printer's camera off again, unless someone is watching it.
                if (!network && CameraStreamHandler.ActiveViewers == 0)
                    await mqtt.SendVideoCaptureControlAsync(false, CancellationToken.None);
            }
        }
        finally
        {
            _capture.Release();
        }
    }

    private static bool UsesNetworkCamera(PrinterProfile printer) =>
        printer.EffectiveCameraSource == "network" && printer.HasNetworkCamera;

    /// <summary>Grabs one frame as name.jpg and name.gray (width x height) in folder. With
    /// skipSeconds, only a frame that arrived that long after connecting: never one the camera
    /// buffered earlier.</summary>
    private async Task<byte[]?> GrabAsync(PrinterProfile printer, string folder, string name, int width, int height,
        double skipSeconds, CancellationToken ct)
    {
        var network = UsesNetworkCamera(printer);
        var url = network ? printer.BuildNetworkCameraRtspUrl() : $"http://{printer.Host}:18088/flv";
        var jpg = Path.Combine(folder, name + ".tmp.jpg");
        var gray = Path.Combine(folder, name + ".tmp.gray");
        try
        {
            var grab = new List<string>();
            if (network) grab.AddRange(["-rtsp_transport", "tcp"]);
            if (skipSeconds > 0) grab.AddRange(["-use_wallclock_as_timestamps", "1"]);
            grab.AddRange(["-i", url]);
            if (skipSeconds > 0) grab.AddRange(["-ss", skipSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            grab.AddRange(["-frames:v", "1"]);
            var filters = new List<string>();
            if (CameraStreamHandler.TransposeFilter(printer.CameraRotationDeg) is { } transpose) filters.Add(transpose);
            filters.Add($"scale={PlateComparison.DetailWidth}:-2");
            grab.AddRange(["-vf", string.Join(',', filters), "-q:v", "4", "-f", "image2", "-y", jpg]);
            if (!await RunFfmpegAsync(grab, ct) || !File.Exists(jpg)) return null;

            var frame = await ConvertToGrayAsync(jpg, gray, width, height, ct);
            if (frame == null) return null;

            File.Move(jpg, Path.Combine(folder, name + ".jpg"), overwrite: true);
            File.Move(gray, Path.Combine(folder, name + ".gray"), overwrite: true);
            return frame;
        }
        finally
        {
            File.Delete(jpg);
            File.Delete(gray);
        }
    }

    // The plate height from the printer's axis report, or null when it does not answer.
    private async Task<double?> QueryPlateHeightAsync(CancellationToken ct)
    {
        try
        {
            var reply = await mqtt.SendGenericQueryAsync("axis", "query", null, ct);
            if (reply is { ValueKind: JsonValueKind.Object } message &&
                message.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("coordinates", out var coordinates) && coordinates.ValueKind == JsonValueKind.Object &&
                coordinates.TryGetProperty("z", out var z) && z.ValueKind == JsonValueKind.Number &&
                z.TryGetDouble(out var value) && double.IsFinite(value))
                return value;
            logger.LogInformation("Plate check: the printer did not report the plate height");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Plate check: could not query the plate height");
        }
        return null;
    }

    private record ReferenceInfo(double? Z);

    private static double? ReadReferenceHeight(string folder)
    {
        var path = Path.Combine(folder, "reference.json");
        try { return File.Exists(path) ? JsonSerializer.Deserialize<ReferenceInfo>(File.ReadAllText(path))?.Z : null; }
        catch (JsonException) { return null; }
    }

    private static List<double> StoredHeights(string printerId) => StoredHeightsIn(HeightsFolder(printerId));

    private static List<double> StoredHeightsIn(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "z*.gray")
            .Select(path => Path.GetFileNameWithoutExtension(path)[1..])
            .Select(tenths => int.TryParse(tenths, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ? value / 10.0 : (double?)null)
            .OfType<double>()
            .ToList();
    }

    // Keeps the new reference for its height, replacing pictures at about the same height and
    // the oldest ones beyond the limit. replaceAll forgets the other heights too, but never a
    // calibration: calibrating again is how to replace that.
    private void SaveReferenceHeight(string printerId, byte[] frame, double? z, bool replaceAll)
    {
        var folder = Folder(printerId);
        var heights = HeightsFolder(printerId);
        if (replaceAll && CalibrationInfo(printerId) == null && Directory.Exists(heights))
            Directory.Delete(heights, recursive: true);
        File.WriteAllText(Path.Combine(folder, "reference.json"), JsonSerializer.Serialize(new ReferenceInfo(z)));
        if (z is not { } height) return;

        Directory.CreateDirectory(heights);
        foreach (var stored in StoredHeights(printerId).Where(h => Math.Abs(h - height) <= ReplaceDistance))
            DeleteHeight(heights, stored);
        File.WriteAllBytes(HeightPath(printerId, height), frame);
        var image = Path.Combine(folder, "reference.jpg");
        if (File.Exists(image)) File.Copy(image, HeightFile(heights, height, ".jpg"), overwrite: true);
        foreach (var old in new DirectoryInfo(heights).GetFiles("z*.gray")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxHeights))
        {
            old.Delete();
            File.Delete(Path.ChangeExtension(old.FullName, ".jpg"));
        }
    }

    private static void DeleteHeight(string heights, double z)
    {
        File.Delete(HeightFile(heights, z, ".gray"));
        File.Delete(HeightFile(heights, z, ".jpg"));
    }

    // Older versions saved the display JPEG at full detail alongside the small analysis frame.
    // Recover that detail once, under the same lock used to replace the reference.
    private async Task<byte[]?> ReadReferenceAsync(string folder, CancellationToken ct)
    {
        var gray = Path.Combine(folder, "reference.gray");
        if (!File.Exists(gray)) return null;
        var frame = await File.ReadAllBytesAsync(gray, ct);
        var jpg = Path.Combine(folder, "reference.jpg");
        if (frame.Length != PlateComparison.Width * PlateComparison.Height || !File.Exists(jpg)) return frame;

        var temporary = Path.Combine(folder, "reference-upgrade.tmp.gray");
        try
        {
            var upgraded = await ConvertToGrayAsync(jpg, temporary, PlateComparison.DetailWidth, PlateComparison.DetailHeight, ct);
            if (upgraded == null) return frame;
            File.SetLastWriteTimeUtc(temporary, File.GetLastWriteTimeUtc(gray));
            File.Move(temporary, gray, overwrite: true);
            return upgraded;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private async Task<byte[]?> ConvertToGrayAsync(string jpg, string gray, int width, int height, CancellationToken ct)
    {
        if (!await RunFfmpegAsync(["-i", jpg, "-vf", $"scale={width}:{height},format=gray",
                "-f", "rawvideo", "-y", gray], ct)) return null;
        var frame = await File.ReadAllBytesAsync(gray, ct);
        return frame.Length == width * height ? frame : null;
    }

    private async Task<bool> RunFfmpegAsync(IEnumerable<string> arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = config["FfmpegPath"] ?? "ffmpeg",
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);

        using var process = Process.Start(psi);
        if (process == null) return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var errors = process.StandardError.ReadToEndAsync(timeout.Token);
        _ = process.StandardOutput.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            logger.LogWarning("Plate check: ffmpeg timed out");
            return false;
        }
        if (process.ExitCode != 0)
            logger.LogWarning("Plate check: ffmpeg failed ({Code}): {Error}", process.ExitCode, (await errors).Trim());
        return process.ExitCode == 0;
    }
}
