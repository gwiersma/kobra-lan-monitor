using System.Text.Json;

namespace Kobracharmer;

/// <summary>One reading of the air inside an ACE unit.</summary>
public record ClimateSample(DateTimeOffset At, int? Humidity, int? Temperature, bool Drying);

/// <summary>One ACE unit's readings, oldest first.</summary>
public record ClimateUnit(int Id, IReadOnlyList<ClimateSample> Samples);

/// <summary>
/// Humidity and temperature inside every ACE for the last week: one reading per five minutes, plus one
/// when drying starts or stops. Kept per printer in climate.json, so a restart doesn't lose it.
/// </summary>
public class ClimateHistory(string dataDirectory)
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Kept = TimeSpan.FromDays(7);

    private readonly Lock _lock = new();
    private Dictionary<string, Dictionary<int, List<ClimateSample>>>? _printers;

    private string FilePath => Path.Combine(dataDirectory, "climate.json");

    private Dictionary<string, Dictionary<int, List<ClimateSample>>> Printers => _printers ??= Load();

    /// <summary>Adds a reading for each unit that is due one. Returns true when something was stored.</summary>
    public bool Record(string printerId, IReadOnlyList<AceBox> boxes, DateTimeOffset now)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var box in boxes)
            {
                if (box.Humidity == null && box.Temperature == null) continue;
                if (!Printers.TryGetValue(printerId, out var units)) Printers[printerId] = units = [];
                if (!units.TryGetValue(box.Id, out var samples)) units[box.Id] = samples = [];
                var drying = box.DryingOn == true;
                if (samples.Count > 0 && samples[^1].Drying == drying && now - samples[^1].At < Interval) continue;
                samples.Add(new ClimateSample(now, box.Humidity, box.Temperature, drying));
                samples.RemoveAll(sample => now - sample.At > Kept);
                changed = true;
            }
            if (changed) Save();
            return changed;
        }
    }

    public IReadOnlyList<ClimateUnit> Since(string printerId, DateTimeOffset from)
    {
        lock (_lock)
            return Printers.TryGetValue(printerId, out var units)
                ? units.OrderBy(unit => unit.Key)
                    .Select(unit => new ClimateUnit(unit.Key, unit.Value.Where(sample => sample.At >= from).ToArray()))
                    .Where(unit => unit.Samples.Count > 0).ToArray()
                : [];
    }

    private Dictionary<string, Dictionary<int, List<ClimateSample>>> Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, Dictionary<int, List<ClimateSample>>>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            File.Copy(FilePath, FilePath + ".broken", overwrite: true);
            return [];
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(dataDirectory);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(Printers));
        File.Move(tmp, FilePath, overwrite: true);
    }
}

/// <summary>Feeds the active printer's ACE readings into the history.</summary>
public class ClimateHistoryService(PrinterState printerState, AppSettings appSettings, ClimateHistory history,
    ILogger<ClimateHistoryService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (appSettings.ActivePrinter is { } printer && printerState.ConnectionStatus == "connected")
                    history.Record(printer.Id, printerState.AceBoxes, DateTimeOffset.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not store the ACE climate");
            }
            try { await Task.Delay(TimeSpan.FromSeconds(20), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}

internal static class ClimateEndpoints
{
    internal static void MapClimateEndpoints(this WebApplication app) =>
        app.MapGet("/api/climate", (int? hours, AppSettings settings, ClimateHistory history) =>
        {
            var now = DateTimeOffset.UtcNow;
            var span = Math.Clamp(hours ?? 24, 1, (int)ClimateHistory.Kept.TotalHours);
            return Results.Json(new
            {
                printer = settings.ActivePrinter?.Name, from = now.AddHours(-span), to = now,
                units = settings.ActivePrinter is { } printer ? history.Since(printer.Id, now.AddHours(-span)) : [],
            });
        });
}
