namespace KobraLanMonitor;

public record QueueView(
    string? PrinterId,
    string? PrinterName,
    bool PlateClear,
    string? PrinterState,
    bool PrinterConnected,
    bool PrinterStateKnown,
    bool PrinterIdle,
    bool Paused,
    IReadOnlyList<QueueJob> Jobs);

/// <summary>
/// Runs the print queue against the active printer: every few seconds (and right after the user
/// confirms the plate is clear) it feeds the printer's state into <see cref="PrintQueue"/>, and
/// when that says a job is up, uploads the stored G-code to the printer and sends the start command.
/// </summary>
public class PrintQueueService(
    PrinterState printerState,
    AppSettings appSettings,
    MqttMonitorService mqtt,
    ILogger<PrintQueueService> logger) : BackgroundService
{
    private static readonly string[] AllowedExtensions = [".gcode"];

    private readonly PrintQueueStore _store = new(AppSettings.DataDirectory);
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _wake = new(0);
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
        AllowedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase);

    private PrinterObservation Observation() => new(
        printerState.ConnectionStatus == "connected",
        printerState.State,
        !string.IsNullOrEmpty(printerState.FileUploadUrl));

    public QueueView View()
    {
        var printer = appSettings.ActivePrinter;
        var obs = Observation();
        lock (_lock)
        {
            var jobs = printer == null ? [] : Queue.JobsFor(printer.Id);
            return new QueueView(printer?.Id, printer?.Name,
                printer != null && Queue.IsPlateClear(printer.Id),
                obs.State, obs.Connected, PrinterStates.IsKnown(obs.State),
                obs.Connected && PrinterStates.IsIdle(obs.State),
                printer != null && Queue.IsPaused(printer.Id), jobs);
        }
    }

    /// <summary>Stores the upload and appends it to the active printer's queue.</summary>
    public async Task<QueueJob?> AddAsync(string fileName, Stream content, CancellationToken ct, bool hold = false)
    {
        var printer = appSettings.ActivePrinter;
        return printer == null ? null : await AddForPrinterAsync(printer, fileName, content, ct, hold);
    }

    internal async Task<QueueJob> AddForPrinterAsync(PrinterProfile printer, string fileName, Stream content,
        CancellationToken ct, bool hold = false)
    {
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(_store.FilesDirectory);
        var path = _store.PathFor(id);
        QueueJob stored;
        try
        {
            long size;
            await using (var file = File.Create(path))
            {
                await content.CopyToAsync(file, ct);
                size = file.Length;
            }

            GcodeMetadata? metadata = null;
            try
            {
                var (meta, thumbnail) = GcodeMetadataReader.Read(path);
                metadata = meta;
                if (thumbnail != null) await File.WriteAllBytesAsync(_store.ThumbnailPathFor(id), thumbnail.Data, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Metadata is optional, so an unreadable header never blocks queueing the print.
                logger.LogWarning(ex, "Could not read G-code metadata from {FileName}", fileName);
            }

            stored = new QueueJob
            {
                Metadata = metadata,
                Id = id,
                PrinterId = printer.Id,
                FileName = Path.GetFileName(fileName),
                AddedAt = DateTimeOffset.UtcNow,
                SizeBytes = size,
                Status = hold ? QueueJobStatus.Held : QueueJobStatus.Queued,
            };
            lock (_lock)
            {
                Queue.Add(stored);
                try { _store.Save(Queue); }
                catch
                {
                    Queue.Remove(id);
                    throw;
                }
            }
        }
        catch
        {
            _store.DeleteFile(id);
            throw;
        }
        logger.LogInformation("Queued {FileName} ({Size} bytes, {Status}) for printer {Printer}", stored.FileName, stored.SizeBytes, stored.Status, printer.Name);
        _wake.Release();
        return stored;
    }

    /// <summary>The stored thumbnail of a job, or null if it has none.</summary>
    public (string Path, string ContentType)? Thumbnail(string jobId)
    {
        string? contentType;
        lock (_lock) contentType = Queue.Find(jobId)?.Metadata?.ThumbnailContentType;
        var path = _store.ThumbnailPathFor(jobId);
        return contentType != null && File.Exists(path) ? (path, contentType) : null;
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
        }
        return ok;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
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
        lock (_lock)
        {
            toStart = Queue.Observe(printer.Id, obs, DateTimeOffset.UtcNow, out var changed);
            if (changed) _store.Save(Queue);
        }

        if (toStart != null) await StartJobAsync(toStart, ct);
    }

    private async Task StartJobAsync(QueueJob job, CancellationToken ct)
    {
        var uploadUrl = printerState.FileUploadUrl;
        var path = _store.PathFor(job.Id);
        string? error = null;

        if (uploadUrl == null) error = "Printer upload is not available";
        else if (!File.Exists(path)) error = "Stored G-code file is missing";
        else
        {
            logger.LogInformation("Queue: uploading {FileName} to the printer", job.FileName);
            await using var stream = File.OpenRead(path);
            var upload = await PrinterFileUploader.UploadAsync(uploadUrl, job.FileName, stream, stream.Length, logger, ct);
            if (!upload.Ok) error = $"Upload failed: {upload.Error}";
            else if (!await mqtt.SendPrintStartAsync(job.FileName, "/", ct)) error = "No live connection to send the start command";
        }

        lock (_lock)
        {
            if (error == null) Queue.MarkStartSent(job, DateTimeOffset.UtcNow);
            else Queue.MarkFailed(job, error, DateTimeOffset.UtcNow);
            _store.Save(Queue);
        }

        if (error == null) logger.LogInformation("Queue: started {FileName}", job.FileName);
        else logger.LogWarning("Queue: could not start {FileName}: {Error}", job.FileName, error);
    }
}
