using System.Collections.Concurrent;
using System.IO.Compression;
using System.Threading.Channels;

namespace Kobracharmer;

public record QueueView(
    string? PrinterId,
    string? PrinterName,
    bool PlateClear,
    string? PrinterState,
    bool PrinterConnected,
    bool PrinterStateKnown,
    bool PrinterIdle,
    bool Paused,
    IReadOnlyList<QueueJob> Jobs,
    PrintStartOptions? StartDefaults = null,
    // ACE warnings per waiting job (#58): wrong material, empty slot, too little filament left.
    IReadOnlyDictionary<string, string[]>? AceWarnings = null,
    DateTimeOffset? PlateWaitStarted = null,
    string? PlateBlockReason = null,
    // Waiting jobs that need more filament than their spool holds; the queue doesn't start those until accepted.
    IReadOnlyDictionary<string, string>? FilamentShortages = null,
    // The file of an old task the printer still holds; it may refuse new prints because of it.
    string? StuckTask = null)
{
    /// <summary>The state in readable words, for the queue page.</summary>
    public string? PrinterStateLabel => PrinterStates.Label(PrinterState);
}

/// <summary>
/// Runs the print queue against the active printer: every few seconds (and right after the user
/// confirms the plate is clear) it feeds the printer's state into <see cref="PrintQueue"/>, and
/// when that says a job is up, uploads the stored G-code to the printer and sends the start command.
/// </summary>
public class PrintQueueService(
    PrinterState printerState,
    AppSettings appSettings,
    MqttMonitorService mqtt,
    ILogger<PrintQueueService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly PrintQueueStore _store = new(AppSettings.DataDirectory);
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _wake = new(0);
    // Toolpath renders (#59): one at a time in the background, so adding a job never waits for one.
    private readonly Channel<string> _renders = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    private readonly ConcurrentDictionary<string, byte> _rendering = new();
    private PrintQueue? _queue;
    private string? _lastUnknownState;

    private PrintQueue Queue
    {
        get
        {
            if (_queue != null) return _queue;
            lock (_lock)
            {
                if (_queue == null)
                {
                    var (jobs, paused) = _store.Load();
                    _queue = new PrintQueue(jobs, paused);
                }
                return _queue;
            }
        }
    }

    public static bool IsAllowedFile(string fileName) =>
        fileName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase) || SlicerArchive.IsSliced(fileName);

    private PrinterObservation Observation() => new(
        printerState.ConnectionStatus == "connected",
        printerState.State,
        !string.IsNullOrEmpty(printerState.FileUploadUrl));

    public QueueView View(bool includeAceWarnings = true)
    {
        var printer = appSettings.ActivePrinter;
        var obs = Observation();
        lock (_lock)
        {
            var jobs = printer == null ? [] : Queue.JobsFor(printer.Id);
            Dictionary<string, string[]>? warnings = null;
            Dictionary<string, string>? shortages = null;
            if (includeAceWarnings)
            {
                var boxes = printerState.AceBoxes;
                warnings = jobs.Where(job => job.IsPending)
                    .Select(job => (job.Id, Warnings: AceMapping.Warnings(job.Metadata, job.SlotMapping, boxes)))
                    .Where(item => item.Warnings.Length > 0)
                    .ToDictionary(item => item.Id, item => item.Warnings);
                shortages = jobs.Where(job => job.IsPending && !job.LowFilamentAccepted)
                    .Select(job => (job.Id, Text: AceMapping.Shortage(job.Metadata, job.SlotMapping, boxes)))
                    .Where(item => item.Text != null)
                    .ToDictionary(item => item.Id, item => item.Text!);
            }
            return new QueueView(printer?.Id, printer?.Name,
                printer != null && Queue.IsPlateClear(printer.Id),
                obs.State, obs.Connected, PrinterStates.IsKnown(obs.State),
                obs.Connected && PrinterStates.IsIdle(obs.State),
                printer != null && Queue.IsPaused(printer.Id), jobs, printer?.StartOptions, warnings,
                printer == null ? null : Queue.PlateWaitStarted(printer.Id),
                FilamentShortages: shortages,
                StuckTask: obs.Connected ? printerState.StuckTask : null);
        }
    }

    /// <summary>Stores the upload and appends it to the active printer's queue.</summary>
    public async Task<QueueJob?> AddAsync(string fileName, Stream content, CancellationToken ct, bool hold = false,
        PrintStartOptions? startOptions = null)
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return null;
        return SlicerArchive.IsSliced(fileName)
            ? (await AddArchiveAsync(printer, fileName, content, ct, hold, startOptions: startOptions))[0]
            : await AddForPrinterAsync(printer, fileName, content, ct, hold, startOptions);
    }

    internal async Task<QueueJob> AddForPrinterAsync(PrinterProfile printer, string fileName, Stream content,
        CancellationToken ct, bool hold = false, PrintStartOptions? startOptions = null)
    {
        var stored = await StoreAsync(printer, fileName, content, hold, ct, startOptions);
        Commit([stored]);
        return stored;
    }

    internal async Task<QueueJob[]> AddArchiveAsync(PrinterProfile printer, string fileName, Stream content,
        CancellationToken ct, bool hold = false, IReadOnlyList<int>? expectedPlates = null, PrintStartOptions? startOptions = null)
    {
        using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
        var entries = SlicerArchive.ReadGcode(archive);
        var plates = expectedPlates ?? entries.Keys.ToArray();
        if (plates.Any(number => !entries.ContainsKey(number)))
            throw new InvalidDataException("The slicer did not produce G-code for every selected plate.");

        var stored = new List<QueueJob>();
        try
        {
            foreach (var number in plates)
            {
                var entry = entries[number];
                await using var gcode = entry.Open();
                // Number the jobs only when it tells them apart: a single-plate project stays "name.gcode".
                var numbered = plates.Count > 1 || entries.Count > 1 || number != 1;
                var name = SlicerArchive.GcodeName(fileName, numbered ? number : null);
                stored.Add(await StoreAsync(printer, name, gcode, hold, ct, startOptions, entry.Length));
            }
        }
        catch
        {
            foreach (var job in stored) _store.DeleteFile(job.Id);
            throw;
        }

        Commit(stored);
        return stored.ToArray();
    }

    private async Task<QueueJob> StoreAsync(PrinterProfile printer, string fileName, Stream content, bool hold,
        CancellationToken ct, PrintStartOptions? startOptions, long? archiveLength = null)
    {
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_store.FilesDirectory);
        var path = _store.PathFor(id);
        try
        {
            long size;
            await using (var file = File.Create(path))
            {
                if (archiveLength is long length)
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await content.ReadAsync(buffer, ct)) != 0)
                    {
                        if (read > length - file.Length) throw new InvalidDataException("Invalid G-code entry length.");
                        await file.WriteAsync(buffer.AsMemory(0, read), ct);
                    }
                    if (file.Length != length) throw new InvalidDataException("Incomplete G-code entry.");
                }
                else
                    await content.CopyToAsync(file, ct);
                size = file.Length;
            }

            GcodeMetadata? metadata = null;
            try
            {
                var (meta, thumbnail) = GcodeMetadataReader.Read(path);
                metadata = meta with { EdgeMm = GcodeObjects.EdgeDistance(GcodeObjects.Read(path), GcodeMetadataReader.ReadBed(path)) };
                if (thumbnail != null) await File.WriteAllBytesAsync(_store.ThumbnailPathFor(id), thumbnail.Data, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not read G-code metadata from {FileName}", fileName);
            }

            return new QueueJob
            {
                Metadata = metadata,
                Id = id,
                PrinterId = printer.Id,
                FileName = Path.GetFileName(fileName),
                AddedAt = DateTimeOffset.UtcNow,
                SizeBytes = size,
                StartOptions = startOptions is { IsEmpty: false } ? startOptions : null,
                Status = hold ? QueueJobStatus.Held : QueueJobStatus.Queued,
            };
        }
        catch
        {
            _store.DeleteFile(id);
            throw;
        }
    }

    private void Commit(IReadOnlyList<QueueJob> jobs)
    {
        try
        {
            lock (_lock)
            {
                try
                {
                    foreach (var job in jobs) Queue.Add(job);
                    _store.Save(Queue);
                }
                catch
                {
                    foreach (var job in jobs) Queue.Remove(job.Id);
                    throw;
                }
            }
        }
        catch
        {
            foreach (var job in jobs) _store.DeleteFile(job.Id);
            throw;
        }
        foreach (var job in jobs)
            if (job.Metadata?.ThumbnailContentType == null) QueueRender(job.Id);
        _wake.Release();
    }

    /// <summary>
    /// The job's thumbnail: the one in its G-code, otherwise one rendered from the toolpath. When the
    /// render isn't there yet it is queued (also for jobs added before rendering existed) and
    /// <paramref name="pending"/> is true; null without pending means there is no thumbnail.
    /// </summary>
    public (string Path, string ContentType)? Thumbnail(string jobId, out bool pending)
    {
        pending = false;
        QueueJob? job;
        lock (_lock) job = Queue.Find(jobId);
        if (job == null) return null;
        var path = _store.ThumbnailPathFor(jobId);
        if (job.Metadata?.ThumbnailContentType is { } contentType && File.Exists(path)) return (path, contentType);
        var preview = _store.PreviewPathFor(jobId, multiColour: (job.Metadata?.FilamentColours.Count ?? 0) > 1);
        if (File.Exists(preview)) return (preview, "image/png");
        if (_failedRenders.ContainsKey(jobId) || !File.Exists(_store.PathFor(jobId))) return null;
        QueueRender(jobId);
        pending = true;
        return null;
    }

    private readonly ConcurrentDictionary<string, byte> _failedRenders = new();

    private void QueueRender(string jobId)
    {
        if (_rendering.TryAdd(jobId, 0)) _renders.Writer.TryWrite(jobId);
    }

    /// <summary>Renders queued previews one at a time until the service stops.</summary>
    private async Task RenderLoopAsync(CancellationToken ct)
    {
        await foreach (var jobId in _renders.Reader.ReadAllAsync(ct))
        {
            try
            {
                QueueJob? job;
                lock (_lock) job = Queue.Find(jobId);
                if (job == null) continue; // removed while waiting
                var colours = job.Metadata?.FilamentColours ?? [];
                var rendered = await Task.Run(() => RenderPreview(jobId, _store.PathFor(jobId), colours), ct);
                if (!rendered) _failedRenders.TryAdd(jobId, 0);
                lock (_lock) job = Queue.Find(jobId);
                if (job == null) _store.DeleteFile(jobId); // removed while rendering: drop the orphaned preview
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _failedRenders.TryAdd(jobId, 0);
                logger.LogWarning(ex, "Rendering a preview for queue job {JobId} failed", jobId);
            }
            finally
            {
                _rendering.TryRemove(jobId, out _);
            }
        }
    }

    /// <summary>Waits until every queued render is done (tests).</summary>
    internal async Task RendersIdleAsync(CancellationToken ct)
    {
        while (!_rendering.IsEmpty) await Task.Delay(20, ct);
    }

    private readonly SemaphoreSlim _layerBuilds = new(1);

    /// <summary>
    /// The layer index of a job's G-code for the layer viewer (#60), built and cached on first use
    /// (one build at a time). Null when the job or its G-code is gone.
    /// </summary>
    public async Task<LayerIndex?> LayersAsync(string jobId, CancellationToken ct)
    {
        if (GcodePath(jobId) is not { } gcode) return null;
        var (indexPath, layersPath) = (_store.LayerIndexPathFor(jobId), _store.LayersPathFor(jobId));
        if (GcodeLayers.ReadIndex(indexPath, layersPath) is { } cached) return cached;
        await _layerBuilds.WaitAsync(ct);
        try
        {
            if (GcodeLayers.ReadIndex(indexPath, layersPath) is { } built) return built;
            var index = await Task.Run(() => GcodeLayers.Build(gcode, layersPath), ct);
            GcodeLayers.WriteIndex(indexPath, index);
            if (Find(jobId) == null) _store.DeleteFile(jobId); // removed while building
            return index;
        }
        finally
        {
            _layerBuilds.Release();
        }
    }

    /// <summary>The stored layer moves of a job, for <see cref="GcodeLayers.CopyLayersAsync"/>.</summary>
    public string LayersPath(string jobId) => _store.LayersPathFor(jobId);

    public QueueStorage Storage() => _store.Storage();

    /// <summary>The stored G-code of a job (for the layer viewer), or null.</summary>
    public string? GcodePath(string jobId)
    {
        lock (_lock) if (Queue.Find(jobId) == null) return null;
        var path = _store.PathFor(jobId);
        return File.Exists(path) ? path : null;
    }

    /// <summary>The objects in the stored G-code of the file the printer is working on, or null when the queue doesn't have it.</summary>
    internal (IReadOnlyList<GcodeObject> Objects, PrintBed? Bed)? ObjectsOf(string? printerFile)
    {
        if (string.IsNullOrEmpty(printerFile) || appSettings.ActivePrinter is not { } printer) return null;
        var name = Path.GetFileName(printerFile);
        QueueJob? job;
        lock (_lock)
            job = Queue.Jobs.Where(item => item.PrinterId == printer.Id && item.FileName == name && File.Exists(_store.PathFor(item.Id)))
                .OrderByDescending(item => item.IsActive).ThenByDescending(item => item.StartedAt ?? DateTimeOffset.MinValue).FirstOrDefault();
        if (job == null) return null;
        var path = _store.PathFor(job.Id);
        try { return (GcodeObjects.Read(path), GcodeMetadataReader.ReadBed(path)); }
        catch (IOException) { return null; }     // removed meanwhile
    }

    /// <summary>A print is being sent, but the printer itself may still say that it is free.</summary>
    internal bool IsStartingPrint
    {
        get { lock (_lock) return Queue.Jobs.Any(job => job.IsActive && job.PrinterId == appSettings.ActivePrinterId); }
    }

    private bool RenderPreview(string jobId, string gcodePath, IReadOnlyList<string> colours)
    {
        try
        {
            if (!File.Exists(gcodePath) || GcodePreview.Render(gcodePath, colours) is not { } png) return false;
            var target = _store.PreviewPathFor(jobId, multiColour: colours.Count > 1);
            var temporary = target + ".tmp";
            File.WriteAllBytes(temporary, png);
            File.Move(temporary, target, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not render a preview for queue job {JobId}", jobId);
            return false;
        }
    }

    public PrintQueue.RemoveResult Remove(string jobId)
    {
        PrintQueue.RemoveResult result;
        lock (_lock)
        {
            result = Queue.Remove(jobId);
            if (result == PrintQueue.RemoveResult.Removed) _store.Save(Queue);
        }
        if (result == PrintQueue.RemoveResult.Removed) _store.DeleteFile(jobId);
        return result;
    }

    /// <summary>Empties the active printer's waiting jobs (queued and held). Returns how many were removed.</summary>
    public int ClearPending()
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return 0;
        IReadOnlyList<string> removed;
        lock (_lock)
        {
            removed = Queue.ClearPending(printer.Id);
            if (removed.Count > 0) _store.Save(Queue);
        }
        foreach (var id in removed) _store.DeleteFile(id);
        if (removed.Count > 0) logger.LogInformation("Cleared {Count} waiting job(s) for {Printer}", removed.Count, printer.Name);
        return removed.Count;
    }

    /// <summary>Runs a change against the queue under the lock, saves it if it succeeded, and wakes the loop.</summary>
    private bool Mutate(Func<PrintQueue, bool> change)
    {
        bool ok;
        lock (_lock)
        {
            ok = change(Queue);
            if (ok) _store.Save(Queue);
        }
        if (ok) _wake.Release();
        return ok;
    }

    public bool Move(string jobId, int direction) => Mutate(q => q.Move(jobId, direction));

    /// <summary>Saves (or clears, with null) a pending job's ACE slot mapping.</summary>
    public bool SetSlotMapping(string jobId, List<SlotAssignment>? mapping) => Mutate(q =>
    {
        if (q.Find(jobId) is not { IsPending: true } job) return false;
        if (!(job.SlotMapping ?? []).SequenceEqual(mapping ?? [])) job.PrePrintDrying = null;
        job.SlotMapping = mapping;
        return true;
    });

    /// <summary>Sets a waiting job's print-start options (#57); null or empty clears them.</summary>
    public bool SetStartOptions(string jobId, PrintStartOptions? options) => Mutate(q =>
    {
        if (q.Find(jobId) is not { IsPending: true } job) return false;
        if (options is { HasValidDrying: false }) return false;
        if (job.StartOptions?.DryFirst != options?.DryFirst ||
            job.StartOptions?.DryingPreset != options?.DryingPreset ||
            job.StartOptions?.DryingMinutes != options?.DryingMinutes)
            job.PrePrintDrying = null;
        job.StartOptions = options is { IsEmpty: false } ? options : null;
        return true;
    });

    public QueueJob? Find(string jobId)
    {
        lock (_lock) return Queue.Find(jobId);
    }

    public bool SetCopies(string jobId, int copies) => Mutate(q => q.SetCopies(jobId, copies));

    public bool Requeue(string jobId) => Mutate(q => q.Requeue(jobId));

    public bool SetPaused(bool paused)
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return false;
        return Mutate(q =>
        {
            if (paused) q.Pause(printer.Id); else q.Resume(printer.Id);
            return true;
        });
    }

    public bool Release(string jobId) => Mutate(q => q.Release(jobId));

    private string? _loggedShortage;

    /// <summary>Print this waiting job although the spool looks too short for it.</summary>
    public bool AcceptLowFilament(string jobId) => Mutate(q =>
    {
        if (q.Find(jobId) is not { IsPending: true } job) return false;
        job.LowFilamentAccepted = true;
        return true;
    });

    /// <summary>Raised with the printer id after the plate was confirmed clear (by anyone).</summary>
    public event Action<string>? PlateConfirmed;

    public bool ConfirmPlateClear()
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return false;
        bool ok;
        lock (_lock) ok = Queue.ConfirmPlateClear(printer.Id, Observation());
        if (ok)
        {
            logger.LogInformation("Plate confirmed clear for {Printer}", printer.Name);
            _wake.Release();
            PlateConfirmed?.Invoke(printer.Id);
        }
        return ok;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var renders = Task.Run(() => RenderLoopAsync(stoppingToken), CancellationToken.None);
        try
        {
            await QueueLoopAsync(stoppingToken);
        }
        finally
        {
            try { await renders; } catch (OperationCanceledException) { }
        }
    }

    private async Task QueueLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Print queue tick failed");
            }

            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(2), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return;

        var obs = Observation();
        if (obs.Connected && obs.State != null && !PrinterStates.IsKnown(obs.State) && obs.State != _lastUnknownState)
        {
            _lastUnknownState = obs.State;
            logger.LogWarning("Printer reports state '{State}' that the queue doesn't recognise; the queue won't start jobs from it", obs.State);
        }

        QueueJob? toStart;
        QueueJob? toDryBefore = null;
        PrintStartOptions? beforeOptions = null;
        QueueJob? toDry = null;
        (PrintStartOptions Options, List<SlotAssignment>? Slots)? storedFileDrying = null;
        lock (_lock)
        {
            if (mqtt.StartRefusal is { } refusal
                && Queue.Jobs.FirstOrDefault(job => job.PrinterId == printer.Id && job.Status == QueueJobStatus.Starting) is { } refused
                && Queue.StartRefused(refused, refusal, DateTimeOffset.UtcNow))
            {
                logger.LogWarning("Queue: {FileName} did not start: {Reason}", refused.FileName, refusal.Describe());
                _store.Save(Queue);
            }

            toStart = Queue.Observe(printer.Id, obs, DateTimeOffset.UtcNow, out var changed, job =>
            {
                // Never start a print while the app moves the printer (the camera calibration).
                if (mqtt.Moving) return false;
                if (!job.LowFilamentAccepted && AceMapping.Shortage(job.Metadata, job.SlotMapping, printerState.AceBoxes) is { } shortage)
                {
                    if (_loggedShortage != job.Id + shortage)
                        logger.LogWarning("Queue: {FileName} waits: {Shortage}", job.FileName, shortage);
                    _loggedShortage = job.Id + shortage;
                    return false;
                }
                var options = ResolveStartOptions(job);
                if (options.DryFirst != true || !options.HasCustomDrying || job.PrePrintDrying?.Complete == true)
                    return true;
                toDryBefore = job;
                beforeOptions = options;
                return false;
            });
            if (obs.Connected && string.Equals(obs.State, "printing", StringComparison.OrdinalIgnoreCase))
                toDry = Queue.Jobs.FirstOrDefault(job => job.PrinterId == printer.Id
                    && job.Status == QueueJobStatus.Printing && job.PendingDryingBoxes != null);
            storedFileDrying = obs.Connected ? TakeStoredFileDrying(printer.Id, obs.State) : null;
            if (changed) _store.Save(Queue);
        }

        if (storedFileDrying is { } drying)
            await StartDryingDuringPrintAsync(printerState.Filename ?? "", drying.Options, DryingBoxIds(drying.Slots, printerState.AceBoxes), ct);

        if (toStart != null) await StartJobAsync(toStart, ct);
        else if (toDryBefore != null && beforeOptions != null)
            await PrepareDryingBeforePrintAsync(toDryBefore, beforeOptions, ct);
        else if (toDry?.PendingDryingBoxes is { } boxIds && appSettings.ActivePrinter?.Id == toDry.PrinterId)
        {
            await StartDryingDuringPrintAsync(toDry.FileName, ResolveStartOptions(toDry), boxIds, ct);
            lock (_lock)
            {
                toDry.PendingDryingBoxes = null;
                _store.Save(Queue);
            }
        }
    }

    private async Task StartJobAsync(QueueJob job, CancellationToken ct)
    {
        var uploadUrl = printerState.FileUploadUrl;
        var path = _store.PathFor(job.Id);
        string? error = null;
        // Checked before uploading: the printer refuses a mapping to an empty or missing slot (#25).
        var boxes = printerState.AceBoxes;
        var mapping = job.SlotMapping ?? (AceMapping.IsMultiColour(job.Metadata) ? AceMapping.Suggest(job.Metadata, boxes) : null);
        var (amsSettings, mappingError) = AceMapping.ForPrintStart(job.Metadata, mapping, boxes);
        var options = ResolveStartOptions(job);

        foreach (var warning in mappingError == null ? AceMapping.Warnings(job.Metadata, mapping, boxes) : [])
            logger.LogWarning("Queue: starting {FileName} anyway: {Warning}", job.FileName, warning);

        if (mappingError != null) error = mappingError;
        else if (uploadUrl == null) error = "Printer upload is not available";
        else if (!File.Exists(path)) error = "Stored G-code file is missing";
        else
        {
            logger.LogInformation("Queue: uploading {FileName} to the printer", job.FileName);
            // G-code without a thumbnail gets a rendered one for the printer's screen (#56); the
            // stored file stays as it is.
            var (stream, length) = await Task.Run(() => GcodeThumbnails.OpenForUpload(path, job.Metadata), ct);
            await using var _ = stream;
            var upload = await PrinterFileUploader.UploadAsync(uploadUrl, job.FileName, stream, length, logger, ct);
            if (!upload.Ok) error = $"Upload failed: {upload.Error}";
            else if (!await mqtt.SendPrintStartAsync(job.FileName, "/", ct, amsSettings, options.ToTaskSettings()))
                error = "No live connection to send the start command";
        }

        lock (_lock)
        {
            if (error == null)
            {
                if (options.DryDuring == true)
                    job.PendingDryingBoxes = DryingBoxIds(mapping, boxes);
                Queue.MarkStartSent(job, DateTimeOffset.UtcNow);
            }
            else Queue.MarkFailed(job, error, DateTimeOffset.UtcNow);
            _store.Save(Queue);
        }

        if (error == null) logger.LogInformation("Queue: started {FileName}", job.FileName);
        else logger.LogWarning("Queue: could not start {FileName}: {Error}", job.FileName, error);
    }

    // A file started from the printer's own storage that wants drying while it prints: it is no queue job.
    private (string PrinterId, string FileName, PrintStartOptions Options, List<SlotAssignment>? Slots, DateTimeOffset At)? _storedFileDrying;

    /// <summary>
    /// Starts a file that is already on the printer (the Files page). Choices left open follow the printer's
    /// defaults. Drying before the print is the printer's own cycle here: the queue's timed one needs a queue job.
    /// </summary>
    public async Task<bool> StartStoredFileAsync(string fileName, string path, PrintStartOptions? chosen, CancellationToken ct,
        object? amsSettings = null, List<SlotAssignment>? slots = null)
    {
        if (appSettings.ActivePrinter is not { } printer) return false;
        var options = (chosen ?? new PrintStartOptions()).Over(printer.StartOptions);
        if (options.DryFirst == true) options = options with { DryingPreset = null, DryingMinutes = null };
        if (!await mqtt.SendPrintStartAsync(fileName, path, ct, amsSettings, options.ToTaskSettings())) return false;
        lock (_lock)
            _storedFileDrying = options.DryDuring == true ? (printer.Id, fileName, options, slots, _clock.GetUtcNow()) : null;
        return true;
    }

    // The options to dry with now, once that file prints. Forgotten when it doesn't start within half an hour.
    private (PrintStartOptions Options, List<SlotAssignment>? Slots)? TakeStoredFileDrying(string printerId, string? printerStatus)
    {
        if (_storedFileDrying is not { } waiting) return null;
        if (waiting.PrinterId != printerId || _clock.GetUtcNow() - waiting.At > TimeSpan.FromMinutes(30))
        {
            _storedFileDrying = null;
            return null;
        }
        if (!string.Equals(printerStatus, "printing", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(printerState.Filename) != Path.GetFileName(waiting.FileName)) return null;
        _storedFileDrying = null;
        return (waiting.Options, waiting.Slots);
    }

    private async Task StartDryingDuringPrintAsync(string fileName, PrintStartOptions options, int[] boxIds, CancellationToken ct)
    {
        var boxes = printerState.AceBoxes.Where(box => boxIds.Contains(box.Id) && box.DryingOn.HasValue).ToArray();
        if (boxes.Length == 0)
            logger.LogWarning("Queue: no ACE dryer was detected for {FileName}", fileName);

        foreach (var box in boxes.Where(box => box.DryingOn == false))
        {
            var (temp, minutes) = options.DryingSettings(box);
            if (!await mqtt.SendDryingControlAsync(box.Id, true, temp, minutes, ct))
                logger.LogWarning("Queue: could not start drying on ACE {BoxId} for {FileName}", box.Id, fileName);
        }
    }

    private PrintStartOptions ResolveStartOptions(QueueJob job) =>
        (job.StartOptions ?? new PrintStartOptions())
            .Over(appSettings.Printers.FirstOrDefault(p => p.Id == job.PrinterId)?.StartOptions);

    private static int[] DryingBoxIds(List<SlotAssignment>? mapping, IReadOnlyList<AceBox> boxes) =>
        mapping is { Count: > 0 }
            ? mapping.Select(slot => slot.Box).Distinct().ToArray()
            : boxes.Take(1).Select(box => box.Id).ToArray();

    private async Task PrepareDryingBeforePrintAsync(QueueJob job, PrintStartOptions options, CancellationToken ct)
    {
        var boxes = printerState.AceBoxes;
        var now = _clock.GetUtcNow();
        PrePrintDryingCycle cycle;
        lock (_lock)
        {
            if (appSettings.ActivePrinter?.Id != job.PrinterId || Queue.NextQueued(job.PrinterId) != job ||
                Queue.IsPaused(job.PrinterId) || !Queue.IsPlateClear(job.PrinterId) || options != ResolveStartOptions(job))
                return;
            if (job.PrePrintDrying is { } existing)
            {
                CheckDryingBeforePrint(job, existing, boxes, now);
                return;
            }
            if (!File.Exists(_store.PathFor(job.Id)))
            {
                FailBeforeDrying(job, "Stored G-code file is missing.");
                return;
            }

            var mapping = job.SlotMapping ?? (AceMapping.IsMultiColour(job.Metadata) ? AceMapping.Suggest(job.Metadata, boxes) : null);
            var (_, mappingError) = AceMapping.ForPrintStart(job.Metadata, mapping, boxes);
            var boxIds = DryingBoxIds(mapping, boxes);
            var dryers = boxes.Where(box => boxIds.Contains(box.Id) && box.DryingOn.HasValue).ToArray();
            if (mappingError != null || dryers.Length == 0 || dryers.Length != boxIds.Length)
            {
                FailBeforeDrying(job, mappingError ?? "No ACE dryer is available for this job.");
                return;
            }
            if (dryers.Any(box => box.DryingOn == true)) return;

            cycle = new(now, dryers.Select(box =>
            {
                var (temp, minutes) = options.DryingSettings(box);
                return new PrePrintDryingBox(box.Id, temp, minutes);
            }).ToArray());
            job.PrePrintDrying = cycle;
            _store.Save(Queue);
        }

        foreach (var dryer in cycle.Boxes)
        {
            lock (_lock)
            {
                if (appSettings.ActivePrinter?.Id != job.PrinterId || Queue.Find(job.Id) != job ||
                    job.PrePrintDrying != cycle) return;
            }
            if (await mqtt.SendDryingControlAsync(dryer.Id, true, dryer.Temperature, dryer.Minutes, ct)) continue;
            lock (_lock)
            {
                if (Queue.Find(job.Id) == job && job.PrePrintDrying == cycle)
                    FailBeforeDrying(job, $"Could not start drying on ACE {dryer.Id + 1}.");
            }
            return;
        }
    }

    private void CheckDryingBeforePrint(QueueJob job, PrePrintDryingCycle cycle, IReadOnlyList<AceBox> boxes, DateTimeOffset now)
    {
        var progress = new List<PrePrintDryingBox>();
        var complete = true;
        foreach (var dryer in cycle.Boxes)
        {
            var status = boxes.FirstOrDefault(box => box.Id == dryer.Id);
            var expectedEnd = cycle.RequestedAt.AddMinutes(dryer.Minutes);
            var started = dryer.Started || status is { DryingOn: true } &&
                (status.DryingTargetTemp == null || status.DryingTargetTemp == dryer.Temperature) &&
                (status.DryingDurationMinutes == null || status.DryingDurationMinutes == dryer.Minutes);
            if (!started && now - cycle.RequestedAt >= PrintQueue.StartTimeout)
            {
                FailBeforeDrying(job, $"ACE {dryer.Id + 1} did not confirm the requested drying cycle.");
                return;
            }
            if (started && status?.DryingOn == false && now < expectedEnd)
            {
                FailBeforeDrying(job, $"ACE {dryer.Id + 1} stopped before the drying time elapsed.");
                return;
            }
            if (status?.DryingOn == null && now >= expectedEnd + PrintQueue.StartTimeout)
            {
                FailBeforeDrying(job, $"ACE {dryer.Id + 1} no longer reports drying status.");
                return;
            }
            complete &= started && status?.DryingOn == false && now >= expectedEnd;
            progress.Add(dryer with { Started = started });
        }
        if (!complete && cycle.Boxes.SequenceEqual(progress)) return;
        job.PrePrintDrying = cycle with { Boxes = progress.ToArray(), Complete = complete };
        _store.Save(Queue);
        if (complete) _wake.Release();
    }

    private void FailBeforeDrying(QueueJob job, string error)
    {
        Queue.MarkFailed(job, error, _clock.GetUtcNow());
        _store.Save(Queue);
        logger.LogWarning("Queue: could not dry before {FileName}: {Error}", job.FileName, error);
    }
}
