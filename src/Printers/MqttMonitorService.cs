using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Formatter;

namespace Kobracharmer;

public class MqttMonitorService(PrinterState state, AppSettings appSettings, IConfiguration config, ILogger<MqttMonitorService> logger)
    : BackgroundService
{
    private static readonly string[] QueryTypes = ["status", "info", "tempature", "fan", "light", "peripherie", "multiColorBox"];

    private readonly int _queryIntervalSeconds = config.GetValue<int?>("QueryIntervalSeconds") ?? 2;

    // Set only while a live, connected MQTT session exists, so the web layer can send real
    // print-control commands (e.g. the emergency stop button) through the same connection.
    private volatile IMqttClient? _currentClient;
    private volatile string? _queryTopicBase;
    private volatile string? _connectedPrinterId;
    private bool _stopWarned;
    private volatile PrintStartRefusal? _startRefusal;

    /// <summary>The printer's refusal of the last start command, or null while it hasn't refused it.</summary>
    internal PrintStartRefusal? StartRefusal => _startRefusal;
    private volatile string? _printCommandTopic;
    private volatile string? _fileCommandTopic;
    private volatile string? _webFileCommandTopic;
    private volatile string? _lightCommandTopic;
    private volatile string? _multiColorBoxCommandTopic;
    private volatile string? _videoCommandTopic;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingFileRequests = new();

    // Real-world capture (14/09/2026) showed the firmware answers an "axis" query with a genuine
    // "axis/report" broadcast -- but unlike file/video queries, it doesn't echo the requester's own
    // msgid back, so the strict msgid match in _pendingFileRequests never resolves it and the caller
    // times out even though the printer genuinely responded. This is a fallback keyed by query type
    // instead of msgid: the next report of that type resolves it, whichever request is waiting longest.
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingByType = new();

    // The move that is waiting for the printer. Capture of 12/12/2026: a move's final "axis/move"
    // report (state done) carries the firmware's own msgid, not the requester's, so a msgid match
    // never resolved it and every move waited for its timeout. Moves go one at a time (MotionLock),
    // so the next finished move report belongs to this one.
    private TaskCompletionSource<JsonElement>? _pendingMove;

    // Tracks real traffic from the printer, independent of MQTTnet's own IsConnected flag -- a TCP
    // connection can go half-dead (printer stops responding, socket never notices) while IsConnected
    // stays true for hours, since without keepalive there's nothing actively probing it. If no message
    // arrives for too long, that's treated as a dead connection and forces a reconnect.
    private volatile int _lastMessageTicks = Environment.TickCount;
    private static readonly TimeSpan StaleConnectionTimeout = TimeSpan.FromSeconds(30);

    // Set only while ExecuteAsync is inside a RunOnceAsync call, so a printer switch can cancel
    // just that one connection attempt without tearing down the whole BackgroundService the way
    // cancelling stoppingToken itself would.
    private volatile CancellationTokenSource? _switchRequested;

    /// <summary>
    /// Cancels whatever connection is currently active (or connecting) so the monitor loop drops
    /// it and immediately reconnects to whichever printer is now active in AppSettings, instead of
    /// waiting for the current one to fail or for the normal 10s retry delay.
    /// </summary>
    public void NotifyPrinterSwitched() => _switchRequested?.Cancel();

    /// <summary>
    /// Sends a print-control command. Pause/resume are confirmed via live capture of Slicer Next's own
    /// MQTT traffic; "stop" is confirmed against the documented Kobra 3 MQTT command reference
    /// (rvanderp3/kobra-connect docs/mqtt-commands.md) -- not a guess (an earlier "end" inference was wrong).
    /// Like Anycubic Slicer Next (its workbench, 2.0.0.7) it names the print it is about. With "-1" an S1 Max
    /// stopped but kept the task open, and refused every new print until it was turned off (23/12/2026).
    /// Returns false if there's no live connection to send it through -- callers must treat that as a
    /// real failure, not a silent no-op, especially for the emergency stop button.
    /// </summary>
    public async Task<bool> SendPrintCommandAsync(string action, CancellationToken ct)
    {
        var client = _currentClient;
        var topic = _printCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot send print command '{Action}' -- no live MQTT connection", action);
            return false;
        }

        var taskId = state.TaskId ?? "-1";
        var payload = new
        {
            type = "print",
            action,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = new { taskid = taskId },
        };

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.Serialize(payload))
            .Build();

        logger.LogInformation("Sending print command: {Action} (task {TaskId})", action, taskId);
        await client.PublishAsync(message, ct);
        // Every stop from this app comes through here: dashboard, API and Home Assistant.
        if (action == "stop") state.StopRequested(DateTimeOffset.UtcNow);
        return true;
    }

    /// <summary>
    /// Starts printing a file already sitting on the printer's own storage (list-then-print, not an
    /// upload). Topic/payload shape per the documented Kobra 3 MQTT command reference
    /// (rvanderp3/kobra-connect docs/mqtt-commands.md) -- confirmed live: Jason has fired off multiple
    /// real prints from the Monitor UI using this exact command.
    /// </summary>
    /// <summary>The print/start message; ams_settings only when there is a slot mapping.</summary>
    internal static string PrintStartPayload(string fileName, string path, object? amsSettings, DateTimeOffset now, Guid id,
        IReadOnlyDictionary<string, int>? taskSettings = null)
    {
        var data = new Dictionary<string, object?>
        {
            ["taskid"] = "-1",
            ["filename"] = fileName,
            ["filepath"] = path,
            ["filetype"] = 1,
        };
        if (amsSettings != null) data["ams_settings"] = amsSettings;
        if (taskSettings != null) data["task_settings"] = taskSettings;
        return JsonSerializer.Serialize(new
        {
            type = "print",
            action = "start",
            timestamp = now.ToUnixTimeMilliseconds(),
            msgid = id.ToString(),
            data,
        });
    }

    /// <param name="amsSettings">The ACE slot mapping (AceMapping.ForPrintStart), or null to send none.</param>
    /// <param name="taskSettings">Print-start options (PrintStartOptions.ForPrintStart), or null to send none.</param>
    public async Task<bool> SendPrintStartAsync(string fileName, string path, CancellationToken ct, object? amsSettings = null,
        IReadOnlyDictionary<string, int>? taskSettings = null)
    {
        var client = _currentClient;
        var topic = _printCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot start print '{FileName}' -- no live MQTT connection", fileName);
            return false;
        }

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(PrintStartPayload(fileName, path, amsSettings, DateTimeOffset.UtcNow, Guid.NewGuid(), taskSettings))
            .Build();

        logger.LogInformation("Starting print: {FileName}{Mapping}{Options}", fileName,
            amsSettings == null ? "" : " with ACE mapping " + JsonSerializer.Serialize(amsSettings),
            taskSettings == null ? "" : " with task settings " + JsonSerializer.Serialize(taskSettings));
        _startRefusal = null;   // before publishing: the answer can come back right away
        await client.PublishAsync(message, ct);
        return true;
    }

    /// <summary>
    /// Turns a light on/off with a brightness level. Topic/payload confirmed against the documented
    /// Kobra 3 MQTT command reference (rvanderp3/kobra-connect) -- not yet live-verified (no light
    /// toggle has been fired against the real printer). type: 3 = camera light, 1 = head light,
    /// 2 = chamber light (KS1/S1 only). Pass state.LightType when known so it matches whichever
    /// light this printer actually reports.
    /// </summary>
    public async Task<bool> SendLightControlAsync(int lightType, bool on, int brightness, CancellationToken ct)
    {
        var client = _currentClient;
        var topic = _lightCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot control light -- no live MQTT connection");
            return false;
        }

        var payload = new
        {
            type = "light",
            action = "control",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = new { type = lightType, status = on ? 1 : 0, brightness = on ? brightness : 0 },
        };

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.Serialize(payload))
            .Build();

        logger.LogInformation("Setting light type {LightType}: on={On} brightness={Brightness}", lightType, on, brightness);
        await client.PublishAsync(message, ct);
        return true;
    }

    /// <summary>
    /// Tells the printer to start/stop its video encoder. Captured live from Slicer Next's own camera
    /// Play/Stop button -- the printer's :18088/flv stream serves no frames at all until this is sent,
    /// which is why our own camera stream previously appeared to depend on Slicer Next being open.
    /// Topic: .../web/printer/{model}/{device}/video, action "startCapture"/"stopCapture".
    /// </summary>
    public async Task<bool> SendVideoCaptureControlAsync(bool start, CancellationToken ct)
    {
        var client = _currentClient;
        var topic = _videoCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot control video capture -- no live MQTT connection");
            return false;
        }

        var payload = new
        {
            type = "video",
            action = start ? "startCapture" : "stopCapture",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = (object?)null,
        };

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.Serialize(payload))
            .Build();

        logger.LogInformation("Video capture: {Action}", start ? "startCapture" : "stopCapture");
        await client.PublishAsync(message, ct);
        return true;
    }

    /// <summary>
    /// Turns the ACE box's filament dryer on/off. Topic/payload captured live from Slicer Next's own
    /// traffic (WEB-CMD capture) when Jason toggled Drying on in Material Management -- genuinely
    /// confirmed, not an inference: {"type":"multiColorBox","action":"setDry","data":{"multi_color_box":
    /// [{"id":0,"drying_status":{"status":1,"target_temp":50,"duration":480}}]}}.
    /// </summary>
    public async Task<bool> SendDryingControlAsync(int boxId, bool on, int targetTemp, int durationMinutes, CancellationToken ct)
    {
        var maxTemp = state.AceBoxes.FirstOrDefault(box => box.Id == boxId)?.MaxDryingTemp ?? DryingPresets.AceProMaxTemp;
        if (on && !DryingPresets.IsValidCycle(targetTemp, durationMinutes, maxTemp))
            return false;

        var client = _currentClient;
        var topic = _multiColorBoxCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot control drying -- no live MQTT connection");
            return false;
        }

        var payload = new
        {
            type = "multiColorBox",
            action = "setDry",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = new
            {
                multi_color_box = new[]
                {
                    new { id = boxId, drying_status = new { status = on ? 1 : 0, target_temp = targetTemp, duration = durationMinutes } },
                },
            },
        };

        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(JsonSerializer.Serialize(payload))
            .Build();

        logger.LogInformation("Setting ACE {BoxId} drying: on={On} targetTemp={TargetTemp} duration={Duration}", boxId, on, targetTemp, durationMinutes);
        await client.PublishAsync(message, ct);
        return true;
    }

    /// <summary>Sets the material and colour of an ACE slot, as the printer's own screen does.</summary>
    public async Task<bool> SendSlotInfoAsync(int boxId, int slot, string type, string colorHex, CancellationToken ct)
    {
        var client = _currentClient;
        var topic = _multiColorBoxCommandTopic;
        if (client is not { IsConnected: true } || topic == null) return false;
        var rgb = Convert.FromHexString(colorHex.TrimStart('#'));
        var payload = new
        {
            type = "multiColorBox",
            action = "setInfo",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = new { multi_color_box = new[] { new { id = boxId, slots = new[] { new { index = slot, type, color = rgb.Select(part => (int)part).ToArray() } } } } },
        };
        logger.LogInformation("Setting ACE {BoxId} slot {Slot} to {Type} {Color}", boxId, slot, type, colorHex);
        await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload(JsonSerializer.Serialize(payload)).Build(), ct);
        return true;
    }

    /// <summary>How long the printer gets to confirm new settings. An S1 Max answers within a second.</summary>
    internal TimeSpan SettingsTimeout { get; set; } = TimeSpan.FromSeconds(8);

    private readonly SemaphoreSlim _settingsLock = new(1, 1);
    private volatile TaskCompletionSource<bool>? _pendingUpdate;

    /// <summary>
    /// Sets target temperatures, fan speed and print speed, and waits until the printer confirms them.
    /// During a print this is print/update with the number of that print: with "-1" the printer drops the
    /// command without a word (S1 Max, 25/12/2026). Without a print it takes tempature/set and
    /// fan/setSpeed instead, one value per command. Both as Anycubic Slicer Next's workbench (2.0.0.7) does.
    /// </summary>
    internal async Task<PrintSettingsOutcome> SendPrintSettingsAsync(PrintSettings settings, CancellationToken ct)
    {
        await _settingsLock.WaitAsync(ct);
        try
        {
            var printing = PrinterStates.IsBusy(state.State);
            if (!printing && settings.SpeedMode != null) return PrintSettingsOutcome.NoPrint;

            var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingUpdate = printing ? reply : null;
            if (printing)
            {
                var values = new Dictionary<string, object>();
                if (settings.Nozzle is { } nozzle) values["target_nozzle_temp"] = nozzle;
                if (settings.Bed is { } bed) values["target_hotbed_temp"] = bed;
                foreach (var (name, value) in settings.Fans(state)) values[name] = value;
                if (settings.SpeedMode is { } speed) values["print_speed_mode"] = speed;
                var data = new Dictionary<string, object> { ["settings"] = values };
                if (state.TaskId is { } taskId) data["taskid"] = taskId;
                if (!await PublishCommandAsync("print", "update", data, ct)) return PrintSettingsOutcome.NotConnected;
            }
            else
            {
                if (settings.Nozzle is { } nozzle && !await PublishCommandAsync("tempature", "set",
                        new { type = 0, target_hotbed_temp = 0, target_nozzle_temp = nozzle }, ct)
                    || settings.Bed is { } bed && !await PublishCommandAsync("tempature", "set",
                        new { type = 1, target_hotbed_temp = bed, target_nozzle_temp = 0 }, ct))
                    return PrintSettingsOutcome.NotConnected;
                foreach (var (name, value) in settings.Fans(state))
                    if (!await PublishCommandAsync("fan", "setSpeed", new Dictionary<string, int> { [name] = value }, ct))
                        return PrintSettingsOutcome.NotConnected;
            }

            // Either the printer's answer, or its next report with the new values.
            var deadline = DateTimeOffset.UtcNow + SettingsTimeout;
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (reply.Task.IsCompleted)
                    return await reply.Task ? PrintSettingsOutcome.Confirmed : PrintSettingsOutcome.Refused;
                if (settings.MatchedBy(state)) return PrintSettingsOutcome.Confirmed;
                await Task.Delay(100, ct);
            }
            logger.LogWarning("The printer did not confirm the new settings: {Settings}", settings);
            return PrintSettingsOutcome.Unconfirmed;
        }
        finally
        {
            _pendingUpdate = null;
            _settingsLock.Release();
        }
    }

    /// <summary>
    /// Sends a command and waits until the printer's reports show its result, so nothing is called done that
    /// the printer ignored. The app asks for those reports every few seconds anyway.
    /// </summary>
    internal async Task<PrintSettingsOutcome> ConfirmAsync(Task<bool> send, Func<PrinterState, bool> done, CancellationToken ct)
    {
        if (!await send) return PrintSettingsOutcome.NotConnected;
        var deadline = DateTimeOffset.UtcNow + SettingsTimeout;
        while (!done(state))
        {
            if (DateTimeOffset.UtcNow >= deadline) return PrintSettingsOutcome.Unconfirmed;
            await Task.Delay(100, ct);
        }
        return PrintSettingsOutcome.Confirmed;
    }

    internal Task<PrintSettingsOutcome> SetLightAsync(int lightType, bool on, int brightness, CancellationToken ct) =>
        ConfirmAsync(SendLightControlAsync(lightType, on, brightness, ct), printer => printer.LightOn == on, ct);

    internal Task<PrintSettingsOutcome> SetDryingAsync(int boxId, bool on, int targetTemp, int durationMinutes, CancellationToken ct) =>
        ConfirmAsync(SendDryingControlAsync(boxId, on, targetTemp, durationMinutes, ct),
            printer => printer.AceBoxes.FirstOrDefault(box => box.Id == boxId)?.DryingOn == on, ct);

    /// <summary>Run-out refill: whether this ACE goes on with a matching spool when one runs out. As Slicer Next sends it.</summary>
    internal Task<PrintSettingsOutcome> SetAutoFeedAsync(int boxId, bool on, CancellationToken ct) =>
        ConfirmAsync(PublishCommandAsync("multiColorBox", "setAutoFeed",
            new { multi_color_box = new[] { new { id = boxId, auto_feed = on ? 1 : 0 } } }, ct),
            printer => printer.AceBoxes.FirstOrDefault(box => box.Id == boxId)?.AutoFeed == on, ct);

    /// <summary>type: 1 loads, 2 unloads.</summary>
    internal async Task<PrintSettingsOutcome> FeedFilamentAsync(int boxId, int slot, int type, Func<PrinterState, bool> done, CancellationToken ct)
    {
        _choreRefused = false;
        var outcome = await ConfirmAsync(PublishCommandAsync("multiColorBox", "feedFilament",
            new { multi_color_box = new[] { new { id = boxId, feed_status = new { slot_index = slot, type } } } }, ct),
            printer => _choreRefused || done(printer), ct);
        return _choreRefused ? PrintSettingsOutcome.Refused : outcome;
    }

    /// <summary>Not every printer reports the calibration itself; one that gets busy has started it too.</summary>
    internal async Task<PrintSettingsOutcome> StartCalibrationAsync(string[] items, Func<PrinterState, bool> started, CancellationToken ct)
    {
        _choreRefused = false;
        var outcome = await ConfirmAsync(PublishCommandAsync("calibration", "start", new { target_items = items }, ct),
            printer => _choreRefused || started(printer) || !printer.CanMove, ct);
        return _choreRefused ? PrintSettingsOutcome.Refused : outcome;
    }

    private volatile bool _choreRefused;

    private static bool RefusesChore(string type, JsonElement report) =>
        (type, PrintStartRefusal.Text(report, "action")) is ("multiColorBox", "feedFilament") or ("calibration", "start")
        && (PrintStartRefusal.Text(report, "state") == "failed" || PrintStartRefusal.Text(report, "code") is not (null or "200" or "0"));

    private async Task<bool> PublishCommandAsync(string type, string action, object data, CancellationToken ct)
    {
        var client = _currentClient;
        var topicBase = _queryTopicBase;
        if (client is not { IsConnected: true } || topicBase == null)
        {
            logger.LogWarning("Cannot send {Type}/{Action} -- no live MQTT connection", type, action);
            return false;
        }
        var json = JsonSerializer.Serialize(data);
        logger.LogInformation("Sending {Type}/{Action}: {Data}", type, action, json);
        await client.PublishAsync(new MqttApplicationMessageBuilder()
            .WithTopic($"{topicBase}/{type}")
            .WithPayload(JsonSerializer.Serialize(new
            {
                type,
                action,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                msgid = Guid.NewGuid().ToString(),
                data,
            }))
            .Build(), ct);
        return true;
    }

    /// <summary>
    /// Sends a storage file command (list/delete on local cache or USB, or fileDetails for a thumbnail)
    /// and awaits the matching response by msgid. list/delete confirmed live against the real printer;
    /// fileDetails topic/shape confirmed by capturing Slicer Next's own live traffic (WEB-CMD capture).
    /// Set <paramref name="useWebTopic"/> for fileDetails, which Slicer Next sends via the "web" sender
    /// topic rather than the "slicer" sender topic list/delete use. Returns null on no connection or a
    /// timed-out response.
    /// </summary>
    public async Task<JsonElement?> SendFileCommandAsync(string action, object? data, CancellationToken ct, bool useWebTopic = false)
    {
        var client = _currentClient;
        var topic = useWebTopic ? _webFileCommandTopic : _fileCommandTopic;
        if (client is not { IsConnected: true } || topic == null)
        {
            logger.LogWarning("Cannot send file command '{Action}' -- no live MQTT connection", action);
            return null;
        }

        var msgid = Guid.NewGuid().ToString();
        var payload = new
        {
            type = "file",
            action,
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid,
            data,
        };

        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFileRequests[msgid] = tcs;

        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(JsonSerializer.Serialize(payload))
                .Build();

            logger.LogInformation("Sending file command: {Action} (msgid {Msgid})", action, msgid);
            await client.PublishAsync(message, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("File command '{Action}' timed out waiting for a response", action);
                return null;
            }
        }
        finally
        {
            _pendingFileRequests.TryRemove(msgid, out _);
        }
    }

    /// <summary>
    /// Sends a query on any type/action pair and waits for the answer with the same msgid, like
    /// <see cref="SendFileCommandAsync"/>. Used for the toolhead position.
    /// </summary>
    public Task<JsonElement?> SendGenericQueryAsync(string type, string action, object? data, CancellationToken ct)
        => SendRequestAsync(type, action, data, ct);

    /// <summary>Held while the app moves the printer (a manual move, or the camera calibration
    /// moving the plate for minutes). The queue starts no print meanwhile.</summary>
    internal SemaphoreSlim MotionLock { get; } = new(1, 1);

    internal bool Moving => MotionLock.CurrentCount == 0 || state.ChoreRunning;

    /// <summary>Homes X and Y, then Z, as two commands: Z homes with the head in a known place.
    /// Stops after a refused or unanswered X/Y homing.</summary>
    internal async Task<JsonElement?> SendHomeAllAsync(string printerId)
    {
        var xy = await SendAxisMoveAsync(printerId, 4, 2, 0);
        if (!MoveSucceeded(xy)) return xy;
        // The printer reports busy for a moment after homing; the Z command needs it idle.
        for (var waited = 0; !state.CanMove; waited += 250)
        {
            if (waited >= 20_000) return null;
            await Task.Delay(250);
        }
        return await SendAxisMoveAsync(printerId, 3, 2, 0);
    }

    internal static bool MoveSucceeded(JsonElement? reply) =>
        reply is { } message && message.TryGetProperty("state", out var result) &&
        result.ValueKind == JsonValueKind.String && (result.ValueEquals("done") || result.ValueEquals("success"));

    internal Task<JsonElement?> SendAxisMoveAsync(string printerId, int axis, int moveType, int distance)
        => SendRequestAsync("axis", "move", new { axis, move_type = moveType, distance },
            CancellationToken.None, printerId);

    private async Task<JsonElement?> SendRequestAsync(string type, string action, object? data,
        CancellationToken ct, string? motionPrinterId = null)
    {
        var client = _currentClient;
        var topicBase = _queryTopicBase;
        var connectedPrinterId = _connectedPrinterId;
        if (client is not { IsConnected: true } || topicBase == null || client != _currentClient) return null;
        if (motionPrinterId != null && (motionPrinterId != connectedPrinterId ||
            motionPrinterId != appSettings.ActivePrinterId ||
            _switchRequested?.IsCancellationRequested != false || !state.CanMove))
            return null;

        var msgid = Guid.NewGuid().ToString();
        var payload = new { type, action, timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), msgid, data };
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingFileRequests[msgid] = tcs;
        // Only registered as the type-fallback if nothing else is already waiting on this type --
        // deliberately not a queue, so a flood of the same query type can't pile up stale waiters.
        if (motionPrinterId == null) _pendingByType.TryAdd(type, tcs);
        else Interlocked.Exchange(ref _pendingMove, tcs)?.TrySetCanceled();

        try
        {
            var message = new MqttApplicationMessageBuilder()
                .WithTopic($"{topicBase}/{type}")
                .WithPayload(JsonSerializer.Serialize(payload))
                .Build();
            await client.PublishAsync(message, ct);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(motionPrinterId == null ? 10 : 60));
            try
            {
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null;
            }
        }
        finally
        {
            _pendingFileRequests.TryRemove(msgid, out _);
            // Only remove it if it's still ours -- a later SendGenericQueryAsync call for the same
            // type may have already registered its own tcs in the meantime.
            _pendingByType.TryRemove(new KeyValuePair<string, TaskCompletionSource<JsonElement>>(type, tcs));
            Interlocked.CompareExchange(ref _pendingMove, null, tcs);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var activePrinter = appSettings.ActivePrinter;
            if (activePrinter == null || string.IsNullOrEmpty(activePrinter.Host))
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            var switchCts = new CancellationTokenSource();
            _switchRequested = switchCts;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, switchCts.Token);
            var wasSwitch = false;

            try
            {
                await RunOnceAsync(activePrinter.Id, activePrinter.Host, linkedCts.Token);
            }
            catch (OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested) break;
                wasSwitch = switchCts.IsCancellationRequested;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "MQTT monitor loop failed, retrying in 10s");
                state.ConnectionStatus = "error";
                state.Error = ex.Message;
            }
            finally
            {
                _switchRequested = null;
                switchCts.Dispose();
                _currentClient = null;
                _printCommandTopic = null;
                _fileCommandTopic = null;
                _webFileCommandTopic = null;
                _lightCommandTopic = null;
                _multiColorBoxCommandTopic = null;
                _videoCommandTopic = null;
                foreach (var key in _pendingFileRequests.Keys.ToArray())
                {
                    if (_pendingFileRequests.TryRemove(key, out var pending))
                        pending.TrySetCanceled();
                }
                _pendingByType.Clear();
                Interlocked.Exchange(ref _pendingMove, null)?.TrySetCanceled();
            }

            if (stoppingToken.IsCancellationRequested) break;
            // A printer switch means a different host is already waiting to be connected to --
            // reconnect immediately instead of sitting through the normal 10s retry delay.
            if (wasSwitch) continue;

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task RunOnceAsync(string printerId, string printerHost, CancellationToken ct)
    {
        logger.LogInformation("Discovering LAN credentials for {Host}", printerHost);
        state.ConnectionStatus = "connecting";
        state.InvalidateMotionStatus();
        var creds = await LanCredentialDiscovery.DiscoverAsync(printerHost, ct);
        ct.ThrowIfCancellationRequested();
        state.SlicerPrinterModel = new(printerHost, creds.ModelId, creds.ModelName);

        var brokerUri = new Uri(creds.Broker.Replace("mqtts://", "https://"));
        var clientCert = X509Certificate2.CreateFromPem(creds.DeviceCrt, creds.DevicePk);

        var mqttFactory = new MqttClientFactory();
        using var client = mqttFactory.CreateMqttClient();

        // The printer reports on .../printer/<category>/<modelId>/<deviceId>/... (category
        // is usually "public"), while queries are published to .../web/printer/<modelId>/<deviceId>/<type>.
        // Confirmed against ha-anycubic-kobra-x-lan's coordinator.py.
        var reportSubscription = $"anycubic/anycubicCloud/v1/printer/+/{creds.ModelId}/{creds.DeviceId}/#";
        var queryTopicBase = $"anycubic/anycubicCloud/v1/web/printer/{creds.ModelId}/{creds.DeviceId}";
        // File commands (list/delete) must go out on the "slicer" sender topic, per the documented
        // Kobra 3 MQTT command reference (rvanderp3/kobra-connect) and confirmed independently by
        // SlimQuiggle/KobraCache, an open-source tool with this working live.
        var slicerTopicBase = $"anycubic/anycubicCloud/v1/slicer/printer/{creds.ModelId}/{creds.DeviceId}";

        client.ApplicationMessageReceivedAsync += e =>
        {
            _lastMessageTicks = Environment.TickCount;

            var topic = e.ApplicationMessage.Topic;
            var payloadText = e.ApplicationMessage.ConvertPayloadToString();

            try
            {
                if (string.IsNullOrEmpty(payloadText)) return Task.CompletedTask;

                using var doc = JsonDocument.Parse(payloadText);
                var report = doc.RootElement;
                var axisMove = report.TryGetProperty("type", out var kind) && kind.ValueKind == JsonValueKind.String
                    && kind.ValueEquals("axis") && report.TryGetProperty("action", out var action)
                    && action.ValueKind == JsonValueKind.String && action.ValueEquals("move");
                var moveFinished = axisMove && report.TryGetProperty("state", out var result)
                    && result.ValueKind == JsonValueKind.String
                    && (result.ValueEquals("done") || result.ValueEquals("success") || result.ValueEquals("failed"));

                // Some messages on this msgid are bare acks like {"msgid":"..."} with no "type" -- those
                // aren't the real response, so don't consume the pending request for them; wait for the
                // one that actually carries a "type" field.
                var consumedByMsgid = false;
                if ((!axisMove || moveFinished) &&
                    doc.RootElement.TryGetProperty("msgid", out var msgidEl) && msgidEl.ValueKind == JsonValueKind.String
                    && msgidEl.GetString() is { } msgid && doc.RootElement.TryGetProperty("type", out _)
                    && _pendingFileRequests.TryRemove(msgid, out var pending))
                {
                    pending.TrySetResult(doc.RootElement.Clone());
                    consumedByMsgid = true;
                }

                var reportType = doc.RootElement.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString()!
                    : topic.Split('/')[^1];

                // Fallback for types (confirmed for "axis" 14/09/2026) whose reply never carries the
                // requester's own msgid -- see _pendingByType's own comment for the full story.
                if (!axisMove && !consumedByMsgid && _pendingByType.TryRemove(reportType, out var typePending))
                {
                    typePending.TrySetResult(doc.RootElement.Clone());
                }
                if (moveFinished && Interlocked.Exchange(ref _pendingMove, null) is { } movePending)
                    movePending.TrySetResult(doc.RootElement.Clone());

                logger.LogInformation("MQTT <- {Topic} ({Type})", topic, reportType);
                // The raw payload, for when a report is parsed wrong (#83): enable with
                // Logging__LogLevel__Kobracharmer.MqttMonitorService=Debug.
                logger.LogDebug("MQTT payload {Type}: {Payload}", reportType, payloadText);
                if (reportType == "print") OnPrintReport(doc.RootElement);
                if (!ct.IsCancellationRequested) state.ApplyMessage(reportType, doc.RootElement);
                if (RefusesChore(reportType, report)) _choreRefused = true;
                // After the state has the new values, so whoever waited sees them.
                if (reportType == "print" && PrintStartRefusal.Text(report, "action") == "update"
                    && PrintStartRefusal.Text(report, "state") is { } updated)
                    _pendingUpdate?.TrySetResult(updated != "failed" && PrintStartRefusal.Text(report, "code") is null or "200");
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to parse MQTT message on topic {Topic}: {Payload}", topic, payloadText);
            }

            return Task.CompletedTask;
        };

        var options = new MqttClientOptionsBuilder()
            .WithClientId($"KobraLanMonitor-{Guid.NewGuid():N}")
            .WithTcpServer(brokerUri.Host, brokerUri.Port)
            .WithCredentials(creds.Username, creds.Password)
            .WithProtocolVersion(MqttProtocolVersion.V311)
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTlsOptions(o =>
            {
                o.UseTls();
                o.WithClientCertificates(new List<X509Certificate2> { clientCert });
                o.WithCertificateValidationHandler(_ => true);
            })
            .WithCleanSession()
            .Build();

        logger.LogInformation("Connecting to MQTT broker {Broker}", creds.Broker);
        await client.ConnectAsync(options, ct);
        state.ConnectionStatus = "connected";
        state.Error = null;

        var subResult = await client.SubscribeAsync(
            new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(reportSubscription)
                .Build(), ct);
        foreach (var item in subResult.Items)
        {
            logger.LogInformation("Subscribed to {Topic}: {Result}", item.TopicFilter.Topic, item.ResultCode);
        }

        _queryTopicBase = queryTopicBase;
        _printCommandTopic = $"{queryTopicBase}/print";
        _fileCommandTopic = $"{slicerTopicBase}/file";
        _webFileCommandTopic = $"{queryTopicBase}/file";
        _lightCommandTopic = $"{queryTopicBase}/light";
        _multiColorBoxCommandTopic = $"{queryTopicBase}/multiColorBox";
        _videoCommandTopic = $"{queryTopicBase}/video";
        _connectedPrinterId = printerId;
        _currentClient = client;
        _lastMessageTicks = Environment.TickCount;

        while (!ct.IsCancellationRequested && client.IsConnected)
        {
            if (IsConnectionStale())
            {
                logger.LogWarning(
                    "No MQTT traffic received in over {Seconds}s despite IsConnected still reporting true -- " +
                    "treating the connection as dead and forcing a reconnect", StaleConnectionTimeout.TotalSeconds);
                break;
            }

            var stopUnconfirmed = state.StopStatusAt(DateTimeOffset.UtcNow) == "unconfirmed";
            if (stopUnconfirmed && !_stopWarned)
                logger.LogWarning("The printer has not confirmed the stop command and still reports '{State}'", state.State);
            _stopWarned = stopUnconfirmed;

            foreach (var queryType in QueryTypes)
            {
                await PublishQueryAsync(client, queryTopicBase, queryType, ct);
            }
            if (state.CanCalibrate == true && state.Calibration?.Status is null or "running") await PublishQueryAsync(client, queryTopicBase, "calibration", ct);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_queryIntervalSeconds), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        state.ConnectionStatus = "disconnected";
    }

    // Always logged with code and message: this is the only place the printer says why a print didn't start.
    private void OnPrintReport(JsonElement report)
    {
        var refusal = PrintStartRefusal.From(report);
        if (refusal != null) _startRefusal = refusal;
        logger.Log(refusal != null ? LogLevel.Warning : LogLevel.Information,
            "Print report: action={Action} state={State} code={Code} msg={Message}",
            PrintStartRefusal.Text(report, "action"), PrintStartRefusal.Text(report, "state"),
            PrintStartRefusal.Text(report, "code"), PrintStartRefusal.Text(report, "msg"));
    }

    /// <summary>
    /// True once too long has passed since any MQTT message was actually received, regardless of what
    /// MQTTnet's own IsConnected flag reports. Uses Environment.TickCount so this stays correct across
    /// its ~25-day wraparound (plain subtraction is the standard-safe idiom for that).
    /// </summary>
    private bool IsConnectionStale() =>
        unchecked(Environment.TickCount - _lastMessageTicks) > StaleConnectionTimeout.TotalMilliseconds;

    private async Task PublishQueryAsync(IMqttClient client, string queryTopicBase, string queryType, CancellationToken ct)
    {
        var payload = new
        {
            type = queryType,
            action = queryType is "multiColorBox" or "calibration" ? "getInfo" : "query",
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            msgid = Guid.NewGuid().ToString(),
            data = (object?)null,
        };

        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"{queryTopicBase}/{queryType}")
            .WithPayload(JsonSerializer.Serialize(payload))
            .Build();

        await client.PublishAsync(message, ct);
    }
}
