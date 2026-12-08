using System.Diagnostics;
using System.Text.Json;

namespace KobraLanMonitor;

/// <summary>The last camera check of a printer's plate.</summary>
public record PlateCheckResult(string Status, double? ChangedPercent, DateTimeOffset CheckedAt, string? Message = null)
{
    public const string Empty = "empty", Object = "object", Unknown = "unknown";
}

/// <summary>
/// Camera check of the build plate (#81). When the plate is confirmed clear it saves a frame of the
/// empty plate as the reference. When the queue then waits for the plate again (a print finished),
/// it takes a new frame and compares it (<see cref="PlateComparison"/>). The result is advice next
/// to the Plate is clear button; only with AutoConfirm on does an empty plate confirm itself.
///
/// Frames come from the same camera as the live stream (the printer's own, or a network camera)
/// through ffmpeg: one JPEG to show, and the same frame as a small greyscale image to compare.
/// Files per printer under data/plate/&lt;printer id&gt;/.
///
/// The printer lowers the plate after a print, by an amount that depends on the print, and the
/// camera sees a plate at another height differently. So each reference also records the plate
/// height (Z) and is kept per height under heights/; a check compares only with a picture taken at
/// the same height. Without one, the check says so instead of reporting an object.
/// </summary>
public sealed class PlateCheckService(
    AppSettings appSettings,
    PrintQueueService queue,
    MqttMonitorService mqtt,
    IConfiguration config,
    ILogger<PlateCheckService> logger) : BackgroundService
{
    public const string ObjectOnBuildPlate = "object_on_build_plate";
    public const string PlateNotConfirmed = "plate_not_confirmed";
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(15);
    internal const double HeightTolerance = 2.0;
    private const int MaxHeights = 30;
    private readonly SemaphoreSlim _capture = new(1, 1);
    private readonly Dictionary<string, PlateCheckResult> _results = new();
    private readonly Lock _lock = new();

    public static string Folder(string printerId) =>
        Path.Combine(AppSettings.DataDirectory, "plate", string.Concat(printerId.Where(char.IsLetterOrDigit)));

    public static string ImagePath(string printerId, string name) => Path.Combine(Folder(printerId), name + ".jpg");

    private static string HeightsFolder(string printerId) => Path.Combine(Folder(printerId), "heights");

    private static string HeightPath(string printerId, double z) =>
        Path.Combine(HeightsFolder(printerId), FormattableString.Invariant($"z{Math.Round(z * 10):0}.gray"));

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
        try { await CaptureReferenceAsync(printer, CancellationToken.None); }
        catch (Exception ex) { logger.LogWarning(ex, "Plate check: could not take a reference frame"); }
    }

    /// <summary>Takes a new picture of the empty plate. <paramref name="replaceAll"/> forgets the
    /// pictures at other heights too (the user retook the reference, so the old ones may be wrong).</summary>
    public async Task<bool> CaptureReferenceAsync(PrinterProfile printer, CancellationToken ct, bool replaceAll = false)
    {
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
        PlateCheckResult result;
        if (!HasReference(printer.Id))
            result = new(PlateCheckResult.Unknown, null, checkedAt,
                "No picture of the empty plate yet. It is taken the next time you confirm the plate is clear.");
        else if (await CaptureAsync(printer, "current", ct) is not { } capture)
            result = new(PlateCheckResult.Unknown, null, checkedAt, "The camera gave no picture.");
        else if (capture.OtherHeight)
            result = new(PlateCheckResult.Unknown, null, checkedAt, FormattableString.Invariant(
                $"The plate is at another height (Z {capture.Z:0.#} mm) than in the picture of the empty plate (Z {capture.ReferenceZ:0.#} mm). Confirm the plate is clear once at this height; later checks at this height then use that picture."));
        else
        {
            var comparison = PlateComparison.Compare(capture.Reference ?? [], capture.Frame, Settings(printer));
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

    // Checks once each time the queue starts waiting for the plate (a print finished, or the app
    // started with the printer idle), after a short wait so the printer has finished moving.
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        (string PrinterId, DateTimeOffset? Started)? currentWait = null;
        var checkedThisWait = false;
        DateTimeOffset? waitingFrom = null;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var printer = appSettings.ActivePrinter;
                var view = queue.View();
                var waiting = printer != null && view.PrinterConnected && view.PrinterIdle && !view.PlateClear;
                if (!waiting || printer == null)
                {
                    waitingFrom = null;
                    currentWait = null;
                    continue;
                }
                var wait = (printer.Id, view.PlateWaitStarted);
                if (currentWait != wait)
                {
                    currentWait = wait;
                    waitingFrom = DateTimeOffset.UtcNow;
                    checkedThisWait = false;
                }
                var settings = Settings(printer);
                if (!settings.Enabled || checkedThisWait || DateTimeOffset.UtcNow - waitingFrom < SettleDelay) continue;

                checkedThisWait = true;
                var result = await CheckAsync(printer, stoppingToken);
                var latest = queue.View();
                if (settings.AutoConfirm && result.Status == PlateCheckResult.Empty && latest.PrinterIdle &&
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
            var network = printer.EffectiveCameraSource == "network" && printer.HasNetworkCamera;
            var url = network ? printer.BuildNetworkCameraRtspUrl() : $"http://{printer.Host}:18088/flv";
            if (!network)
            {
                // The printer's camera serves no frames until its encoder is started (see CameraStreamHandler).
                await mqtt.SendVideoCaptureControlAsync(true, ct);
                await Task.Delay(1500, ct);
            }

            var jpg = Path.Combine(folder, name + ".tmp.jpg");
            var gray = Path.Combine(folder, name + ".tmp.gray");
            try
            {
                var grab = new List<string>();
                if (network) grab.AddRange(["-rtsp_transport", "tcp"]);
                grab.AddRange(["-i", url, "-frames:v", "1"]);
                var filters = new List<string>();
                if (CameraStreamHandler.TransposeFilter(printer.CameraRotationDeg) is { } transpose) filters.Add(transpose);
                filters.Add($"scale={PlateComparison.DetailWidth}:-2");
                grab.AddRange(["-vf", string.Join(',', filters), "-q:v", "4", "-f", "image2", "-y", jpg]);
                if (!await RunFfmpegAsync(grab, ct) || !File.Exists(jpg)) return null;

                var frame = await ConvertToGrayAsync(jpg, gray, width, height, ct);
                if (frame == null) return null;

                File.Move(jpg, Path.Combine(folder, name + ".jpg"), overwrite: true);
                File.Move(gray, Path.Combine(folder, name + ".gray"), overwrite: true);
                if (name == "reference") SaveReferenceHeight(printer.Id, frame, z, replaceAll);
                return (frame, reference, z, referenceZ, otherHeight);
            }
            finally
            {
                File.Delete(jpg);
                File.Delete(gray);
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

    private static List<double> StoredHeights(string printerId)
    {
        var folder = HeightsFolder(printerId);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "z*.gray")
            .Select(path => Path.GetFileNameWithoutExtension(path)[1..])
            .Select(tenths => int.TryParse(tenths, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var value) ? value / 10.0 : (double?)null)
            .OfType<double>()
            .ToList();
    }

    // Keeps the new reference for its height, replacing pictures at about the same height and
    // the oldest ones beyond the limit.
    private void SaveReferenceHeight(string printerId, byte[] frame, double? z, bool replaceAll)
    {
        var folder = Folder(printerId);
        var heights = HeightsFolder(printerId);
        if (replaceAll && Directory.Exists(heights)) Directory.Delete(heights, recursive: true);
        File.WriteAllText(Path.Combine(folder, "reference.json"), JsonSerializer.Serialize(new ReferenceInfo(z)));
        if (z is not { } height) return;

        Directory.CreateDirectory(heights);
        foreach (var stored in StoredHeights(printerId).Where(h => Math.Abs(h - height) <= HeightTolerance))
            File.Delete(HeightPath(printerId, stored));
        File.WriteAllBytes(HeightPath(printerId, height), frame);
        foreach (var old in new DirectoryInfo(heights).GetFiles("z*.gray")
                     .OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxHeights))
            old.Delete();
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
