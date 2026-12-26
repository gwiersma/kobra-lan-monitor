using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Server;

namespace Kobracharmer.Tests.Fakes;

/// <summary>
/// A stand-in for a Kobra printer on the LAN (#54), speaking what the app uses:
/// - HTTP /info and /ctrl: the credential handshake (token, signed request, AES-CBC encrypted reply);
/// - an MQTT broker with TLS: answers the app's queries with reports, and records its commands;
/// - HTTP /upload: the G-code upload (multipart "filename" + "gcode").
/// Report payloads follow PrinterState's parsing; values that a real printer sends differently
/// (state names, slot status) are set by the tests.
/// </summary>
public sealed class FakePrinter : IAsyncDisposable
{
    public const string ModelId = "20024";
    public const string DeviceId = "fake-device";
    private const string Token = "0123456789abcdefFEDCBA9876543210";   // 32 chars: [..16] signs, [16..32] is the AES key
    private const string Iv = "fake-iv-16-bytes";

    private readonly HttpListener _http = new();
    private readonly MqttServer _mqtt;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _httpLoop;

    public int HttpPort { get; }
    public int MqttPort { get; }
    public string State { get; set; } = "free";
    /// <summary>The printer's own state, next to its project's <see cref="State"/>; null leaves it out.</summary>
    public string? PrinterStatus { get; set; }
    public int TaskId { get; set; }
    public string? Filename { get; set; }
    public int? SpeedMode { get; private set; }
    public int NozzleTarget { get; private set; }
    public int BedTarget { get; private set; }
    public int FanSpeed { get; private set; }
    public int AuxFanSpeed { get; private set; }
    public int BoxFanLevel { get; set; }
    public bool LightOn { get; private set; }
    /// <summary>Whether the light and ACE commands are ignored, as by a printer that is busy.</summary>
    public bool Deaf { get; set; }
    /// <summary>ACE units as the multiColorBox report's "multi_color_box" array.</summary>
    public object[] AceBoxes { get; set; } = [];
    public ConcurrentQueue<(string Topic, JsonElement Payload)> Commands { get; } = new();
    public ConcurrentQueue<(string FileName, byte[] Content)> Uploads { get; } = new();

    private FakePrinter(int httpPort, int mqttPort, MqttServer mqtt)
    {
        HttpPort = httpPort;
        MqttPort = mqttPort;
        _mqtt = mqtt;
        _http.Prefixes.Add($"http://127.0.0.1:{httpPort}/");
        _http.Start();
        _httpLoop = Task.Run(ServeHttpAsync);
        _mqtt.InterceptingPublishAsync += OnPublishAsync;
    }

    public static async Task<FakePrinter> StartAsync()
    {
        var mqttPort = FreePort();
        using var serverCertificate = SelfSigned("CN=fake-printer");
        var pfx = X509CertificateLoader.LoadPkcs12(serverCertificate.Export(X509ContentType.Pfx), null);
        var options = new MqttServerOptionsBuilder()
            .WithoutDefaultEndpoint()
            .WithEncryptedEndpoint()
            .WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback)
            .WithEncryptedEndpointPort(mqttPort)
            .Build();
        // A provider rather than WithEncryptionCertificate(bytes): that loads a bare certificate, without the key.
        options.TlsEndpointOptions.CertificateProvider = new LoadedCertificate(pfx);
        // The app presents the per-printer device certificate from /ctrl; accept it like the printer does.
        options.TlsEndpointOptions.ClientCertificateRequired = false;
        options.TlsEndpointOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var server = new MqttServerFactory().CreateMqttServer(options);
        server.ValidatingConnectionAsync += e =>
        {
            e.ReasonCode = e.UserName == "fake-user" && e.Password == "fake-pass"
                ? MQTTnet.Protocol.MqttConnectReasonCode.Success
                : MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
            return Task.CompletedTask;
        };
        await server.StartAsync();
        return new FakePrinter(FreePort(), mqttPort, server);
    }

    /// <summary>Waits until a command on a topic ending with <paramref name="suffix"/> arrives.</summary>
    public async Task<JsonElement> WaitForCommandAsync(string suffix, Func<JsonElement, bool>? match, CancellationToken ct)
    {
        while (true)
        {
            var found = Commands.FirstOrDefault(item => item.Topic.EndsWith(suffix, StringComparison.Ordinal)
                && (match == null || match(item.Payload)));
            if (found.Topic != null) return found.Payload;
            await Task.Delay(50, ct);
        }
    }

    private async Task OnPublishAsync(InterceptingPublishEventArgs e)
    {
        var topic = e.ApplicationMessage.Topic;
        if (e.ClientId == "fake-printer" || !topic.StartsWith($"anycubic/anycubicCloud/v1/", StringComparison.Ordinal)) return;
        JsonElement payload;
        try { payload = JsonDocument.Parse(e.ApplicationMessage.ConvertPayloadToString()).RootElement.Clone(); }
        catch (JsonException) { return; }
        Commands.Enqueue((topic, payload));

        var type = topic.Split('/')[^1];
        object? report = type switch
        {
            "info" => new
            {
                type = "info",
                data = new
                {
                    state = PrinterStatus,
                    features = new { auto_leveling_support = true, calibration_support = CanCalibrate },
                    urls = new { fileUploadurl = $"http://127.0.0.1:{HttpPort}/upload" },
                    project = new { state = State, progress = 0, task_id = TaskId, print_speed_mode = SpeedMode, filename = Filename },
                },
            },
            "multiColorBox" => Ace(payload),
            "light" => Light(payload),
            "skip" => Skip(payload),
            "calibration" => Calibrate(payload),
            "print" when Is(payload, "update") => ApplyUpdate(payload),
            "tempature" => Temperatures(payload),
            "fan" => Fan(payload),
            _ => null,
        };
        if (report == null) return;
        await ReportAsync(type, report);
    }

    private static bool Is(JsonElement payload, string action) =>
        payload.TryGetProperty("action", out var value) && value.ValueEquals(action);

    private static int? Number(JsonElement data, string name) => data.TryGetProperty(name, out var value) ? value.GetInt32() : null;

    // As an S1 Max does (live 25/12/2026): silent when the command doesn't name the running print.
    private object? ApplyUpdate(JsonElement payload)
    {
        var data = payload.GetProperty("data");
        if (State != "printing" || !data.TryGetProperty("taskid", out var task) || task.GetString() != TaskId.ToString()) return null;
        var settings = data.GetProperty("settings");
        SpeedMode = Number(settings, "print_speed_mode") ?? SpeedMode;
        NozzleTarget = Number(settings, "target_nozzle_temp") ?? NozzleTarget;
        BedTarget = Number(settings, "target_hotbed_temp") ?? BedTarget;
        ReadFans(settings);
        return new { type = "print", action = "update", state = "updated", code = 200, data = new { taskid = TaskId.ToString(), settings } };
    }

    // Outside a print. "type" says which of the two targets counts: 0 the nozzle, 1 the bed.
    private object Temperatures(JsonElement payload)
    {
        if (Is(payload, "set") && State != "printing")
        {
            var data = payload.GetProperty("data");
            if (Number(data, "type") == 0) NozzleTarget = Number(data, "target_nozzle_temp") ?? 0;
            else BedTarget = Number(data, "target_hotbed_temp") ?? 0;
        }
        return new { type = "tempature", data = new { target_nozzle_temp = NozzleTarget, target_hotbed_temp = BedTarget } };
    }

    private object Fan(JsonElement payload)
    {
        if (Is(payload, "setSpeed") && State != "printing") ReadFans(payload.GetProperty("data"));
        return new { type = "fan", data = new { fan_speed_pct = FanSpeed, aux_fan_speed_pct = AuxFanSpeed, box_fan_level = BoxFanLevel } };
    }

    private void ReadFans(JsonElement data)
    {
        FanSpeed = Number(data, "fan_speed_pct") ?? FanSpeed;
        AuxFanSpeed = Number(data, "aux_fan_speed_pct") ?? AuxFanSpeed;
        BoxFanLevel = Number(data, "box_fan_level") ?? BoxFanLevel;
    }

    /// <summary>What the last feed command asked: slot and type.</summary>
    public (int Slot, int Type)? Feeding { get; private set; }
    public int FeedCode { get; set; } = 200;
    /// <summary>As the printer reports it; null for one that never answers.</summary>
    public object? Calibration { get; set; }

    public bool CanCalibrate { get; set; } = true;

    private object? Calibrate(JsonElement payload)
    {
        if (!CanCalibrate) return null;
        if (Is(payload, "start") && !Deaf)
            Calibration = new { status = "running", current_item = payload.GetProperty("data").GetProperty("target_items")[0].GetString(), remain_time_s = 300 };
        return Calibration == null ? null : new { type = "calibration", action = "getInfo", code = 200, data = Calibration };
    }

    public string[] Skipped { get; set; } = [];

    private object Skip(JsonElement payload)
    {
        if (Is(payload, "start") && !Deaf)
            Skipped = [.. payload.GetProperty("data").GetProperty("objects_skip_parts").EnumerateArray().Select(part => part.GetString()!)];
        return new { type = "skip", action = payload.GetProperty("action").GetString(), state = "done", code = 200, data = new { objects_skip_parts = Skipped } };
    }

    private object Light(JsonElement payload)
    {
        if (Is(payload, "control") && !Deaf) LightOn = Number(payload.GetProperty("data"), "status") == 1;
        return new { type = "light", data = new { lights = new[] { new { type = 2, status = LightOn ? 1 : 0, brightness = 100 } } } };
    }

    // Auto feed answers with only the changed unit and field, which must not wipe the rest of it.
    private object Ace(JsonElement payload)
    {
        if (Is(payload, "feedFilament") && !Deaf)
        {
            var target = payload.GetProperty("data").GetProperty("multi_color_box")[0];
            var feed = target.GetProperty("feed_status");
            Feeding = (Number(feed, "slot_index")!.Value, Number(feed, "type")!.Value);
            return new { type = "multiColorBox", action = "feedFilament", code = 200, data = new { multi_color_box = new[] { new
                { id = Number(target, "id"), feed_status = new { code = FeedCode, type = Feeding.Value.Type, current_status = Feeding.Value.Type == 3 ? 0 : 1, slot_index = Feeding.Value.Slot } } } } };
        }
        if (!Is(payload, "setAutoFeed") || Deaf) return new { type = "multiColorBox", action = "getInfo", data = new { multi_color_box = AceBoxes } };
        var box = payload.GetProperty("data").GetProperty("multi_color_box")[0];
        AceBoxes = [.. AceBoxes.Select(unit =>
        {
            var copy = JsonSerializer.SerializeToNode(unit)!.AsObject();
            if (copy["id"]!.GetValue<int>() == Number(box, "id")) copy["auto_feed"] = Number(box, "auto_feed");
            return (object)copy;
        })];
        return new { type = "multiColorBox", action = "setAutoFeed", data = new { multi_color_box = new[] { box } } };
    }

    public async Task ReportAsync(string type, object report)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic($"anycubic/anycubicCloud/v1/printer/public/{ModelId}/{DeviceId}/{type}/report")
            .WithPayload(JsonSerializer.Serialize(report))
            .Build();
        await _mqtt.InjectApplicationMessage(new InjectedMqttApplicationMessage(message) { SenderClientId = "fake-printer" });
    }

    private async Task ServeHttpAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _http.GetContextAsync(); }
            catch (Exception) when (_stop.IsCancellationRequested || !_http.IsListening) { return; }
            try { await HandleAsync(context); }
            catch (Exception) { context.Response.StatusCode = 500; }
            finally { context.Response.Close(); }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var path = context.Request.Url!.AbsolutePath;
        if (path == "/info")
        {
            await Json(context, new { token = Token, ctrlInfoUrl = $"http://127.0.0.1:{HttpPort}/ctrl" });
        }
        else if (path == "/ctrl" && context.Request.HttpMethod == "POST")
        {
            // The app signs with md5(md5(token[..16]) + ts + nonce); check it like the printer would.
            var query = context.Request.QueryString;
            var expected = Md5(Md5(Token[..16]) + query["ts"] + query["nonce"]);
            if (query["sign"] != expected)
            {
                await Json(context, new { code = 401 });
                return;
            }
            using var clientCertificate = SelfSigned("CN=fake-client");
            var credentials = JsonSerializer.Serialize(new
            {
                broker = $"mqtts://127.0.0.1:{MqttPort}",
                deviceId = DeviceId,
                username = "fake-user",
                password = "fake-pass",
                devicecrt = clientCertificate.ExportCertificatePem(),
                devicepk = clientCertificate.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem(),
                modeId = ModelId,
                modelName = "Anycubic Kobra 3 Max",
            });
            await Json(context, new { code = 200, data = new { info = Encrypt(credentials), token = Iv } });
        }
        else if (path == "/upload" && context.Request.HttpMethod == "POST")
        {
            using var body = new MemoryStream();
            await context.Request.InputStream.CopyToAsync(body);
            var (name, content) = ReadMultipart(context.Request.ContentType!, body.ToArray());
            Uploads.Enqueue((name, content));
            await Json(context, new { code = 200, message = "success" });
        }
        else
        {
            context.Response.StatusCode = 404;
        }
    }

    // Just enough multipart parsing for the uploader's two fields.
    private static (string FileName, byte[] Content) ReadMultipart(string contentType, byte[] body)
    {
        var boundary = "--" + contentType.Split("boundary=")[1].Trim('"');
        var text = Encoding.Latin1.GetString(body);
        string fileName = "", content = "";
        foreach (var part in text.Split(boundary))
        {
            var split = part.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (split < 0) continue;
            var headers = part[..split];
            var value = part[(split + 4)..].TrimEnd('-').TrimEnd('\r', '\n');
            if (headers.Contains("name=filename")) fileName = value;
            else if (headers.Contains("name=gcode")) content = value;
        }
        return (fileName, Encoding.Latin1.GetBytes(content));
    }

    private static async Task Json(HttpListenerContext context, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(bytes);
    }

    private static string Encrypt(string plain)
    {
        using var aes = Aes.Create();
        aes.Key = Encoding.UTF8.GetBytes(Token[16..32]);
        aes.IV = Encoding.UTF8.GetBytes(Iv);
        return Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(plain), aes.IV));
    }

    private static string Md5(string value) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(value)));

    private static X509Certificate2 SelfSigned(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _http.Stop();
        _http.Close();
        try { await _httpLoop; } catch (Exception) { }
        await _mqtt.StopAsync();
        _mqtt.Dispose();
    }
}

internal sealed class LoadedCertificate(X509Certificate2 certificate) : MQTTnet.Certificates.ICertificateProvider
{
    public X509Certificate2 GetCertificate() => certificate;
}
