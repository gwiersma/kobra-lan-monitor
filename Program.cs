using Kobracharmer;

var builder = WebApplication.CreateBuilder(args);

var httpPort = builder.Configuration.GetValue<int?>("HttpPort") ?? 8899;
builder.WebHost.UseUrls($"http://0.0.0.0:{httpPort}");

var appSettings = AppSettings.Load();
builder.Services.AddSingleton(appSettings);
var spools = new SpoolBook(AppSettings.DataDirectory);
builder.Services.AddSingleton(spools);
builder.Services.AddSingleton(new PrinterState
{
    Spools = boxes => appSettings.ActivePrinterId is { } id ? spools.Apply(id, boxes) : boxes,
});
builder.Services.AddSingleton<MqttMonitorService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MqttMonitorService>());
builder.Services.AddSingleton<PrintQueueService>();
builder.Services.AddSingleton<ObjectSkipping>();
builder.Services.AddSingleton<PrinterChores>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PrintQueueService>());
builder.Services.AddSingleton<PrintStatisticsService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PrintStatisticsService>());
builder.Services.AddSingleton(new ClimateHistory(AppSettings.DataDirectory));
builder.Services.AddHostedService<ClimateHistoryService>();
builder.Services.AddSingleton<PlateCheckService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PlateCheckService>());
builder.Services.AddSingleton<SlicerClient>();
builder.Services.AddSingleton(new SliceProfiles(AppSettings.DataDirectory));
builder.Services.AddSingleton(new SliceImports(AppSettings.DataDirectory));
builder.Services.AddSingleton<SliceJobs>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SliceJobs>());
builder.Services.AddSingleton<HomeAssistantMqttService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HomeAssistantMqttService>());

// G-code files easily exceed the default 30 MB request / 128 MB multipart limits.
const long MaxUploadBytes = 2L * 1024 * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = MaxUploadBytes);
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);

builder.Services.AddHttpClient();
builder.Services.AddSingleton<SlicerToken>();
builder.Services.AddTransient<SlicerTokenHandler>();
builder.Services.AddHttpClient(nameof(SlicerClient)).AddHttpMessageHandler<SlicerTokenHandler>().RemoveAllLoggers();
builder.AddKobraAuth();

var app = builder.Build();
// Write the slicer token file (Compose) at start, so the sidecar has it before the first request.
_ = app.Services.GetRequiredService<SlicerToken>().Value;

// Slicers, Home Assistant and other machines authenticate with keys/tokens, never the browser
// cookie; see ApiAuth for which credential each path takes.
app.Use((context, next) => ApiAuth.Middleware(context, () => next(context), appSettings));

// Browser login (local form, HTTP Basic, OIDC or none), see AuthSetup / AuthGate.
app.UseKobraAuth();

app.UseDefaultFiles();
// Pages and scripts change with every release: the browser must ask each time (a cheap 304 when
// unchanged), or a new page runs with an old cached script and its new buttons do nothing.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
});

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapKobraAuthEndpoints();
app.MapLanguageEndpoints();
app.MapSlicerEndpoints();

app.MapPrinterEndpoints();
app.MapPrinterControlEndpoints();
app.MapQueueEndpoints();
app.MapSettingsEndpoints();
app.MapOctoPrintEndpoints();
app.MapMoonrakerEndpoints();
app.MapPlateEndpoints();
app.MapStatisticsEndpoints();
app.MapClimateEndpoints();
app.MapSpoolEndpoints();

app.Run();
