namespace Kobracharmer;

/// <summary>One printer's statistics as the API, the Maintenance page and Home Assistant show them.</summary>
public record StatisticsView(
    string PrinterId,
    int Prints,
    int PrintsFailed,
    int PrintsWithoutFilamentData,
    double PrintSeconds,
    double FilamentGrams,
    double FilamentCost,
    string Currency,
    double NozzleGrams,
    double NozzleAbrasiveGrams,
    DateTimeOffset? NozzleReplacedAt,
    bool PrintInProgress);

/// <summary>Starting values, e.g. the old Anycubic cloud totals. Unset fields stay as they are.</summary>
public record StatisticsTotalsRequest(
    int? Prints, int? PrintsFailed, double? PrintHours, double? FilamentGrams, double? FilamentCost,
    double? NozzleGrams, double? NozzleAbrasiveGrams);

/// <summary>
/// Counts the active printer's prints (#115): every couple of seconds it feeds the printer state, and
/// the G-code metadata of the queue job being printed, into <see cref="PrintStatisticsRules"/>.
/// Prints started outside the queue count too, without filament data.
/// </summary>
public class PrintStatisticsService(
    PrinterState printerState,
    AppSettings appSettings,
    PrintQueueService queue,
    ILogger<PrintStatisticsService> logger,
    TimeProvider? clock = null,
    SpoolBook? spools = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly PrintStatisticsStore _store = new(AppSettings.DataDirectory);
    private readonly Lock _lock = new();
    private Dictionary<string, PrinterStatistics>? _statistics;

    private Dictionary<string, PrinterStatistics> Statistics => _statistics ??= _store.Load();

    private PrinterStatistics For(string printerId)
    {
        if (!Statistics.TryGetValue(printerId, out var stats)) Statistics[printerId] = stats = new PrinterStatistics();
        return stats;
    }

    public StatisticsView View(string printerId)
    {
        lock (_lock)
        {
            var s = For(printerId);
            return new StatisticsView(printerId, s.Prints, s.PrintsFailed, s.PrintsWithoutFilamentData, s.PrintSeconds,
                s.FilamentGrams, s.FilamentCost, appSettings.FilamentPrices.Currency, s.NozzleGrams, s.NozzleAbrasiveGrams,
                s.NozzleReplacedAt, s.Current != null);
        }
    }

    public void NozzleReplaced(string printerId)
    {
        lock (_lock)
        {
            PrintStatisticsRules.NozzleReplaced(For(printerId), _clock.GetUtcNow());
            _store.Save(Statistics);
        }
        logger.LogInformation("Statistics: nozzle replaced on printer {Printer}", printerId);
    }

    public string? SetTotals(string printerId, StatisticsTotalsRequest request)
    {
        if (new double?[] { request.Prints, request.PrintsFailed, request.PrintHours, request.FilamentGrams, request.FilamentCost,
                request.NozzleGrams, request.NozzleAbrasiveGrams }.Any(v => v is < 0 || v is { } d && !double.IsFinite(d)))
            return "values must be 0 or more";
        lock (_lock)
        {
            var s = For(printerId);
            var prints = request.Prints ?? s.Prints;
            var failed = request.PrintsFailed ?? s.PrintsFailed;
            if (failed > prints) return "failed prints can't be more than prints";
            s.Prints = prints;
            s.PrintsFailed = failed;
            if (request.PrintHours is { } hours) s.PrintSeconds = hours * 3600;
            if (request.FilamentGrams is { } grams) s.FilamentGrams = grams;
            if (request.FilamentCost is { } cost) s.FilamentCost = cost;
            if (request.NozzleGrams is { } nozzle) s.NozzleGrams = nozzle;
            if (request.NozzleAbrasiveGrams is { } abrasive) s.NozzleAbrasiveGrams = abrasive;
            if (s.NozzleAbrasiveGrams > s.NozzleGrams) s.NozzleGrams = s.NozzleAbrasiveGrams;
            _store.Save(Statistics);
        }
        logger.LogInformation("Statistics: totals set for printer {Printer}", printerId);
        return null;
    }

    /// <summary>Statistics of a removed printer go with it.</summary>
    public void Forget(string printerId)
    {
        lock (_lock)
            if (Statistics.Remove(printerId)) _store.Save(Statistics);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { Tick(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Statistics tick failed");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal void Tick()
    {
        var printer = appSettings.ActivePrinter;
        if (printer == null) return;
        var file = printerState.Filename;
        var observation = new StatisticsObservation(printerState.ConnectionStatus == "connected", printerState.State,
            file, printerState.Progress, printerState.ElapsedTimeSeconds);
        lock (_lock)
        {
            var stats = For(printer.Id);
            // The queue job's G-code says how much filament the print takes; only looked up while unknown.
            var job = (stats.Current?.GramsPerFilament == null || stats.Current.Slots == null) && !string.IsNullOrEmpty(file)
                ? HaDiscovery.QueueJobFor(queue.View(includeAceWarnings: false).Jobs, file)
                : null;
            var metadata = stats.Current?.GramsPerFilament == null ? job?.Metadata : null;
            var (wasCounted, wasFailed, tracked) = (stats.Prints, stats.PrintsFailed, stats.Current);
            if (tracked is { Slots: null, GramsPerFilament: not null } && job is { IsActive: true })
                tracked.Slots = AceMapping.FeedingSlots(job.Metadata, job.SlotMapping, printerState.AceBoxes);
            if (!PrintStatisticsRules.Observe(stats, observation, metadata, appSettings.FilamentPrices, _clock.GetUtcNow())) return;
            _store.Save(Statistics);
            if (stats.Prints != wasCounted && tracked != null && spools != null)
            {
                spools.Use(printer.Id, tracked.UsedPerSlot(ok: stats.PrintsFailed == wasFailed));
                printerState.RefreshSpools();
            }
            if (stats.Prints != wasCounted)
                logger.LogInformation("Statistics: print {Count} on {Printer} counted ({State})", stats.Prints, printer.Name, observation.State);
        }
    }
}

internal static class StatisticsEndpoints
{
    public record PricesRequest(string? Currency, double? DefaultPerKg, Dictionary<string, double>? PerKg);

    internal static void MapStatisticsEndpoints(this WebApplication app)
    {
        var appSettings = app.Services.GetRequiredService<AppSettings>();
        string? PrinterId(string? requested) =>
            requested != null ? appSettings.Printers.FirstOrDefault(p => p.Id == requested)?.Id : appSettings.ActivePrinterId;

        app.MapGet("/api/statistics", (string? printerId, PrintStatisticsService statistics) =>
            PrinterId(printerId) is { } id ? Results.Json(statistics.View(id)) : Results.NotFound(new { error = "no such printer" }));

        app.MapPut("/api/statistics", (string? printerId, StatisticsTotalsRequest request, PrintStatisticsService statistics) =>
        {
            if (PrinterId(printerId) is not { } id) return Results.NotFound(new { error = "no such printer" });
            return statistics.SetTotals(id, request) is { } error ? Results.BadRequest(new { error }) : Results.Json(statistics.View(id));
        });

        app.MapPost("/api/statistics/nozzle-replaced", (string? printerId, PrintStatisticsService statistics) =>
        {
            if (PrinterId(printerId) is not { } id) return Results.NotFound(new { error = "no such printer" });
            statistics.NozzleReplaced(id);
            return Results.Json(statistics.View(id));
        });

        app.MapGet("/api/settings/filament-prices", () => Results.Json(appSettings.FilamentPrices));

        app.MapPut("/api/settings/filament-prices", (PricesRequest request) =>
        {
            var currency = (request.Currency ?? appSettings.FilamentPrices.Currency).Trim().ToUpperInvariant();
            if (currency.Length != 3 || !currency.All(char.IsAsciiLetter))
                return Results.BadRequest(new { error = "currency must be a 3-letter code such as EUR" });
            var perKg = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var (type, price) in request.PerKg ?? [])
            {
                if (string.IsNullOrWhiteSpace(type)) continue;
                if (price is < 0 or > 10000 || !double.IsFinite(price))
                    return Results.BadRequest(new { error = $"price for {type} must be 0-10000" });
                perKg[type.Trim()] = price;
            }
            if (request.DefaultPerKg is < 0 or > 10000) return Results.BadRequest(new { error = "default price must be 0-10000" });
            appSettings.FilamentPrices = new FilamentPrices { Currency = currency, DefaultPerKg = request.DefaultPerKg, PerKg = perKg };
            appSettings.Save();
            return Results.Json(appSettings.FilamentPrices);
        });
    }
}
