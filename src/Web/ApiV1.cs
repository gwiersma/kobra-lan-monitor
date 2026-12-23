namespace Kobracharmer;

/// <summary>
/// Stable, token-authenticated API for home automation (Home Assistant's `rest`, `rest_command`
/// and MJPEG camera). Flat JSON with plain names, so HA templates stay simple. Authentication is
/// done by <see cref="ApiAuth"/> before these handlers run.
/// </summary>
public static class ApiV1
{
    public record StatusResponse(
        bool Connected,
        string? Printer,
        string? State,
        bool Printing,
        int? Progress,
        int? Layer,
        int? TotalLayers,
        int? RemainingSeconds,
        int? ElapsedSeconds,
        string? FileName,
        int? NozzleTemp,
        int? NozzleTarget,
        int? BedTemp,
        int? BedTarget,
        int? FanPercent,
        bool? LightOn,
        QueueStatus Queue,
        int? SpeedMode = null,
        AceStatus? Ace = null,
        IReadOnlyList<AceStatus>? MoreAces = null);

    /// <summary>An ACE unit: "ace" is the first, "moreAces" has the others. Slots and units are numbered from 1 here, as on the printer's screen.</summary>
    public record AceStatus(
        int? Temp,
        int? Humidity,
        int? LoadedSlot,
        bool? AutoFeed,
        bool? Drying,
        int? DryingTargetTemp,
        int? DryingDurationMinutes,
        int? DryingRemainingMinutes,
        string? DryingPreset,
        IReadOnlyList<AceSlotStatus> Slots,
        int Number = 1);

    public record AceSlotStatus(int Slot, string Type, string Color, int? RemainingPercent, bool Ready, int? RemainingGrams = null);

    public record QueueStatus(
        int Waiting,
        int OnHold,
        string? NextJob,
        string? CurrentJob,
        bool PlateClear,
        bool Paused,
        bool WaitingForPlate,
        // Why the next job doesn't start: its spool holds too little filament.
        string? FilamentShortage = null);

    public record TemperatureRequest(int? Nozzle, int? Bed);
    public record LightRequest(bool On);

    public static StatusResponse BuildStatus(PrinterStateSnapshot s, QueueView q)
    {
        var waiting = q.Jobs.Where(j => j.Status == QueueJobStatus.Queued).ToList();
        var current = q.Jobs.FirstOrDefault(j => j.IsActive);
        var queue = new QueueStatus(
            Waiting: waiting.Count,
            OnHold: q.Jobs.Count(j => j.Status == QueueJobStatus.Held),
            NextJob: waiting.FirstOrDefault()?.FileName,
            CurrentJob: current?.FileName,
            PlateClear: q.PlateClear,
            Paused: q.Paused,
            // The same condition the dashboard banner uses: this is the "go clear the plate" signal.
            WaitingForPlate: q.PrinterIdle && !q.PlateClear && !q.Paused && waiting.Count > 0,
            FilamentShortage: waiting.FirstOrDefault() is { } next ? q.FilamentShortages?.GetValueOrDefault(next.Id) : null);

        return new StatusResponse(
            Connected: s.ConnectionStatus == "connected",
            Printer: q.PrinterName,
            State: s.State,
            Printing: PrinterStates.IsBusy(s.State),
            Progress: s.Progress,
            Layer: s.CurrLayer,
            TotalLayers: s.TotalLayers,
            RemainingSeconds: s.RemainTimeSeconds,
            ElapsedSeconds: s.ElapsedTimeSeconds,
            FileName: s.Filename,
            NozzleTemp: s.NozzleTemp,
            NozzleTarget: s.NozzleTargetTemp,
            BedTemp: s.BedTemp,
            BedTarget: s.BedTargetTemp,
            FanPercent: s.FanSpeedPct,
            LightOn: s.LightOn,
            Queue: queue,
            SpeedMode: s.PrintSpeedMode,
            Ace: BuildAce(s.AceBoxes.FirstOrDefault()),
            MoreAces: s.AceBoxes.Skip(1).Select(box => BuildAce(box)!).ToArray());
    }

    private static AceStatus? BuildAce(AceBox? box) => box == null ? null : new AceStatus(
        Temp: box.Temperature,
        Humidity: box.Humidity,
        // The printer reports -1 (or nothing) when no slot is loaded.
        LoadedSlot: box.LoadedSlot is int loaded and >= 0 ? loaded + 1 : null,
        AutoFeed: box.AutoFeed,
        Drying: box.DryingOn,
        DryingTargetTemp: box.DryingTargetTemp,
        DryingDurationMinutes: box.DryingDurationMinutes,
        DryingRemainingMinutes: box.DryingRemainingMinutes,
        DryingPreset: box.SuggestedDryingPreset,
        Slots: (box.Slots ?? []).OrderBy(slot => slot.Index)
            .Select(slot => new AceSlotStatus(slot.Index + 1, slot.Type, slot.ColorHex, slot.RemainingPercent, slot.Usable && slot.Type != "", slot.RemainingGrams))
            .ToArray(),
        Number: box.Id + 1);

    // Limits match what the printer itself accepts in Slicer Next; anything outside is refused
    // here rather than sent and silently clamped.
    public const int MaxNozzleTemp = 300;
    public const int MaxBedTemp = 120;

    public static string? ValidateTemperature(TemperatureRequest req)
    {
        if (req.Nozzle is null && req.Bed is null) return "set nozzle and/or bed";
        if (req.Nozzle is < 0 or > MaxNozzleTemp) return $"nozzle must be 0-{MaxNozzleTemp}";
        if (req.Bed is < 0 or > MaxBedTemp) return $"bed must be 0-{MaxBedTemp}";
        return null;
    }

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api/v1");

        api.MapGet("/status", (PrinterState state, PrintQueueService queue) =>
            Results.Json(BuildStatus(state.Snapshot(), queue.View())));

        api.MapPost("/print/pause", (MqttMonitorService mqtt, CancellationToken ct) => Send(mqtt.SendPrintCommandAsync("pause", ct)));
        api.MapPost("/print/resume", (MqttMonitorService mqtt, CancellationToken ct) => Send(mqtt.SendPrintCommandAsync("resume", ct)));
        // Same command as the dashboard's EMERGENCY STOP: the printer needs a reset afterwards.
        api.MapPost("/print/stop", (MqttMonitorService mqtt, CancellationToken ct) => Send(mqtt.SendPrintCommandAsync("stop", ct)));

        api.MapPost("/light", (LightRequest req, MqttMonitorService mqtt, PrinterState state, CancellationToken ct) =>
            Send(mqtt.SendLightControlAsync(state.LightType ?? 1, req.On, 100, ct)));

        api.MapPost("/temperature", (TemperatureRequest req, MqttMonitorService mqtt, CancellationToken ct) =>
        {
            if (ValidateTemperature(req) is { } error) return Task.FromResult(Results.BadRequest(new { error }));
            var settings = new Dictionary<string, object>();
            if (req.Nozzle is { } n) settings["target_nozzle_temp"] = n;
            if (req.Bed is { } b) settings["target_hotbed_temp"] = b;
            return Send(mqtt.SendPrintUpdateAsync(settings, ct));
        });

        api.MapPost("/queue/plate-cleared", (PrintQueueService queue) => queue.ConfirmPlateClear()
            ? Results.Ok(new { ok = true })
            : Results.Conflict(new { error = "the printer is busy or not connected" }));

        api.MapPost("/queue/pause", (PrintQueueService queue) =>
            queue.SetPaused(true) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));
        api.MapPost("/queue/resume", (PrintQueueService queue) =>
            queue.SetPaused(false) ? Results.Ok(new { ok = true }) : Results.Conflict(new { error = "no active printer" }));
    }

    private static async Task<IResult> Send(Task<bool> command) =>
        await command ? Results.Ok(new { ok = true }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
}

/// <summary>
/// Machine authentication, checked before the browser-cookie login:
/// - slicer endpoints (OctoPrint subset, and the Moonraker subset under /server and /printer) take
///   the slicer key in X-Api-Key;
/// - /api/v1/* takes the API token as "Authorization: Bearer …" or X-Api-Key;
/// - the camera stream also accepts the API token as ?token=…, because Home Assistant's MJPEG
///   camera can't send headers. Without a token it falls back to the normal cookie login.
/// The two keys are separate on purpose: the slicer key can only upload, the API token can control
/// the printer.
/// </summary>
public static class ApiAuth
{
    public const string AuthenticatedItem = "MachineAuthenticated";

    public enum Kind { None, Slicer, Api, Stream }

    public static Kind Classify(PathString path)
    {
        if (path.Equals("/api/version", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/files/local", StringComparison.OrdinalIgnoreCase)
            // The Moonraker subset for OrcaSlicer's printer agent (#92).
            || path.StartsWithSegments("/server", StringComparison.OrdinalIgnoreCase)
            || path.StartsWithSegments("/printer", StringComparison.OrdinalIgnoreCase)) return Kind.Slicer;
        if (path.StartsWithSegments("/api/v1", StringComparison.OrdinalIgnoreCase)) return Kind.Api;
        if (path.Equals("/api/stream.mjpg", StringComparison.OrdinalIgnoreCase)
            || path.Equals("/api/stream.ts", StringComparison.OrdinalIgnoreCase)) return Kind.Stream;
        return Kind.None;
    }

    public static string? PresentedToken(HttpRequest req, bool allowQuery)
    {
        var auth = req.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return auth["Bearer ".Length..].Trim();
        var header = req.Headers["X-Api-Key"].ToString();
        if (!string.IsNullOrEmpty(header)) return header;
        return allowQuery ? req.Query["token"].ToString() : null;
    }

    public static async Task Middleware(HttpContext context, Func<Task> next, AppSettings settings)
    {
        var kind = Classify(context.Request.Path);
        switch (kind)
        {
            case Kind.None:
                await next();
                return;

            case Kind.Slicer:
                if (!ApiKeys.Verify(context.Request.Headers["X-Api-Key"].ToString(), settings.SlicerApiKeyHash))
                {
                    await Reject(context, "Invalid or missing X-Api-Key");
                    return;
                }
                break;

            case Kind.Api:
                if (!ApiKeys.Verify(PresentedToken(context.Request, allowQuery: false), settings.ApiTokenHash))
                {
                    await Reject(context, "Invalid or missing API token (Authorization: Bearer <token>)");
                    return;
                }
                break;

            case Kind.Stream:
                var token = PresentedToken(context.Request, allowQuery: true);
                if (string.IsNullOrEmpty(token))
                {
                    await next(); // browser: cookie login decides
                    return;
                }
                if (!ApiKeys.Verify(token, settings.ApiTokenHash))
                {
                    await Reject(context, "Invalid API token");
                    return;
                }
                break;
        }

        context.Items[AuthenticatedItem] = true;
        await next();
    }

    private static async Task Reject(HttpContext context, string error)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await context.Response.WriteAsJsonAsync(new { error });
    }
}
