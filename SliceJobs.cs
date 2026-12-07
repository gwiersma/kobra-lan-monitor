using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;

namespace KobraLanMonitor;

internal record SliceJob(Guid Id, string PrinterId, string FileName, string Status, string? Error = null);
internal record SlicerInfo(string PackageVersion, string ProfileVersion,
    string? AvailablePackageVersion, string? AvailableProfileVersion);

internal sealed class SlicerClient(IHttpClientFactory clients, IConfiguration configuration)
{
    internal const int MaxModelBytes = 100 * 1024 * 1024;
    internal const int MaxProfileBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly Uri? _url = Uri.TryCreate(configuration["Slicer:Url"]?.TrimEnd('/') + "/", UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" ? url : null;
    private readonly int _timeout = Math.Clamp(configuration.GetValue("Slicer:TimeoutSeconds", 120), 1, 3600);

    public async Task<SlicerInfo?> InfoAsync(CancellationToken ct)
    {
        if (_url == null) return null;
        using var client = clients.CreateClient(nameof(SlicerClient));
        client.Timeout = TimeSpan.FromSeconds(2);
        try
        {
            return await client.GetFromJsonAsync<SlicerInfo>(new Uri(_url, "healthz"), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<JsonElement?> DefaultsAsync(CancellationToken ct)
    {
        if (_url == null) return null;
        using var client = clients.CreateClient(nameof(SlicerClient));
        client.Timeout = TimeSpan.FromSeconds(2);
        return await client.GetFromJsonAsync<JsonElement>(new Uri(_url, "profiles"), ct);
    }

    // The catalog only changes with the sidecar's profile bundle, so one copy per bundle version is enough.
    private SlicerCatalog? _catalog;

    public async Task<SlicerCatalog?> CatalogAsync(CancellationToken ct)
    {
        var info = await InfoAsync(ct);
        if (info == null) return null;
        if (_catalog is { } cached && cached.Version == info.ProfileVersion) return cached;
        using var client = clients.CreateClient(nameof(SlicerClient));
        client.Timeout = TimeSpan.FromSeconds(15);
        try
        {
            return _catalog = await client.GetFromJsonAsync<SlicerCatalog>(new Uri(_url!, "catalog"), JsonOptions, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<string> SliceAsync(string directory, CancellationToken ct)
    {
        using var client = clients.CreateClient(nameof(SlicerClient));
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(_timeout + 15));
        await using var model = File.OpenRead(Path.Combine(directory, "input.zip"));
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_url!, "slice"));
        request.Headers.Add("X-Slice-Timeout", _timeout.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Content = new StreamContent(model);
        request.Content.Headers.ContentType = new("application/zip");
        request.Content.Headers.ContentLength = model.Length;
        var target = Path.Combine(directory, "output.gcode.3mf");
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.GatewayTimeout)
                throw new SliceException($"Slicing timed out after {_timeout} seconds.");
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadFromJsonAsync<SidecarError>(JsonOptions, deadline.Token);
                throw new SliceException(error?.Error ?? "The slicer could not process this model.");
            }

            await using var archive = File.Create(target);
            await response.Content.CopyToAsync(archive, deadline.Token);
            return target;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SliceException("The slicer did not respond before the timeout.");
        }
        catch (HttpRequestException)
        {
            throw new SliceException("Could not reach the slicer.");
        }
    }

    private record SidecarError(string Error);
}

internal sealed class SliceException(string message) : Exception(message);

internal sealed class SliceJobs(
    SlicerClient slicer, AppSettings settings, PrintQueueService queue, ILogger<SliceJobs> logger) : BackgroundService
{
    private record Work(Guid Id, PrinterProfile Printer, string Directory);
    private readonly Channel<Work> _pending = Channel.CreateUnbounded<Work>(new() { SingleReader = true });
    private readonly SemaphoreSlim _capacity = new(4);
    private readonly Lock _lock = new();
    private readonly List<SliceJob> _jobs = [];

    public SliceJob[] ForPrinter(string? id)
    {
        lock (_lock) return _jobs.Where(job => job.PrinterId == id).ToArray();
    }

    public async Task<SliceJob?> SubmitAsync(PrinterProfile printer, string fileName, Stream model,
        JsonElement? profile, CancellationToken ct, SliceChoice? choice = null)
    {
        if (!_capacity.Wait(0)) return null;
        DirectoryInfo? directory = null;
        var submitted = false;
        try
        {
            directory = Directory.CreateTempSubdirectory("kobra-slice-");
            await using (var file = File.Create(Path.Combine(directory.FullName, "input.zip")))
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
                await using (var entry = zip.CreateEntry("model.stl", CompressionLevel.NoCompression).Open())
                    await model.CopyToAsync(entry, ct);
                if (profile is { } settings)
                {
                    await using var entry = zip.CreateEntry("profile.json").Open();
                    await JsonSerializer.SerializeAsync(entry, settings, cancellationToken: ct);
                }
                else if (choice != null)
                {
                    // The sidecar flattens these catalog profiles itself (selection.json).
                    await using var entry = zip.CreateEntry("selection.json").Open();
                    await JsonSerializer.SerializeAsync(entry,
                        new { machine = choice.Machine, process = choice.Process, filament = choice.Filament }, cancellationToken: ct);
                }
            }

            var job = new SliceJob(Guid.NewGuid(), printer.Id, Path.GetFileName(fileName), "waiting");
            lock (_lock)
            {
                if (!_pending.Writer.TryWrite(new Work(job.Id, printer, directory.FullName))) return null;
                _jobs.Insert(0, job);
                submitted = true;
            }
            return job;
        }
        finally
        {
            if (!submitted)
            {
                if (directory != null) Cleanup(directory.FullName);
                _capacity.Release();
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in _pending.Reader.ReadAllAsync(stoppingToken))
                await RunAsync(work, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        finally
        {
            _pending.Writer.TryComplete();
            while (_pending.Reader.TryRead(out var work)) Cleanup(work.Directory);
        }
    }

    private async Task RunAsync(Work work, CancellationToken ct)
    {
        var job = SetStatus(work.Id, "slicing");
        string? error = null;
        try
        {
            var archivePath = await slicer.SliceAsync(work.Directory, ct);
            using var archive = ZipFile.OpenRead(archivePath);
            var entry = archive.Entries.SingleOrDefault(entry =>
                entry.FullName == "Metadata/plate_1.gcode" && entry.Length > 0);
            if (entry == null) throw new SliceException("The slicer output did not contain G-code for plate 1.");
            if (!settings.Printers.Any(printer => printer.Id == work.Printer.Id))
                throw new SliceException("The selected printer was removed while this model was slicing.");
            await using var gcode = entry.Open();
            await queue.AddForPrinterAsync(work.Printer, Path.ChangeExtension(job.FileName, ".gcode"), gcode, ct);
        }
        catch (SliceException ex)
        {
            error = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Slice job {JobId} failed", job.Id);
            error = "Could not read the slicer output or add it to the print queue.";
        }
        finally
        {
            Cleanup(work.Directory);
            SetStatus(job.Id, error == null ? "done" : "failed", error);
            _capacity.Release();
        }
    }

    private SliceJob SetStatus(Guid id, string status, string? error = null)
    {
        lock (_lock)
        {
            var index = _jobs.FindIndex(job => job.Id == id);
            var job = _jobs[index] = _jobs[index] with { Status = status, Error = error };
            var finished = _jobs.Where(job => job.Status is "done" or "failed").Skip(20).Select(job => job.Id).ToHashSet();
            _jobs.RemoveAll(job => finished.Contains(job.Id));
            return job;
        }
    }

    private void Cleanup(string directory)
    {
        try { Directory.Delete(directory, recursive: true); }
        catch (IOException ex) { logger.LogWarning(ex, "Could not remove slicer workspace {Directory}", directory); }
        catch (UnauthorizedAccessException ex) { logger.LogWarning(ex, "Could not remove slicer workspace {Directory}", directory); }
    }
}
