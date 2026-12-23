using Kobracharmer;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kobracharmer.Tests;

public class ApiV1StatusTests
{
    private static QueueJob Job(string id, QueueJobStatus status) => new()
    {
        Id = id, PrinterId = "p1", FileName = id + ".gcode", Status = status,
    };

    private static QueueView View(bool idle, bool plateClear, bool paused, params QueueJob[] jobs) =>
        new("p1", "Kobra", plateClear, idle ? "free" : "printing", true, true, idle, paused, jobs);

    private static PrinterStateSnapshot Snapshot(string state) =>
        new PrinterState { ConnectionStatus = "connected", State = state, Progress = 42, NozzleTemp = 210 }.Snapshot();

    [Fact]
    public void Waiting_for_plate_when_idle_with_queued_jobs_and_plate_not_cleared()
    {
        var s = ApiV1.BuildStatus(Snapshot("free"), View(idle: true, plateClear: false, paused: false,
            Job("a", QueueJobStatus.Queued), Job("b", QueueJobStatus.Held), Job("c", QueueJobStatus.Queued)));

        Assert.True(s.Queue.WaitingForPlate);
        Assert.Equal(2, s.Queue.Waiting);
        Assert.Equal(1, s.Queue.OnHold);
        Assert.Equal("a.gcode", s.Queue.NextJob);
        Assert.True(s.Connected);
        Assert.False(s.Printing);
        Assert.Equal(42, s.Progress);
        Assert.Equal("Kobra", s.Printer);
    }

    [Theory]
    [InlineData(false, false, false)] // printer busy
    [InlineData(true, true, false)]   // plate already confirmed
    [InlineData(true, false, true)]   // queue paused
    public void Not_waiting_for_plate_otherwise(bool idle, bool plateClear, bool paused)
    {
        var s = ApiV1.BuildStatus(Snapshot(idle ? "free" : "printing"), View(idle, plateClear, paused, Job("a", QueueJobStatus.Queued)));
        Assert.False(s.Queue.WaitingForPlate);
    }

    [Fact]
    public void Not_waiting_for_plate_with_only_held_jobs()
    {
        var s = ApiV1.BuildStatus(Snapshot("free"), View(true, false, false, Job("a", QueueJobStatus.Held)));
        Assert.False(s.Queue.WaitingForPlate);
        Assert.Null(s.Queue.NextJob);
    }

    [Fact]
    public void Current_job_and_printing_while_busy()
    {
        var s = ApiV1.BuildStatus(Snapshot("printing"), View(false, false, false, Job("a", QueueJobStatus.Printing)));
        Assert.True(s.Printing);
        Assert.Equal("a.gcode", s.Queue.CurrentJob);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(200, null, true)]
    [InlineData(null, 60, true)]
    [InlineData(0, 0, true)]
    [InlineData(301, null, false)]
    [InlineData(null, 121, false)]
    [InlineData(-1, null, false)]
    public void Temperature_validation(int? nozzle, int? bed, bool valid) =>
        Assert.Equal(valid, ApiV1.ValidateTemperature(new ApiV1.TemperatureRequest(nozzle, bed)) == null);
}

public class ApiAuthTests
{
    [Theory]
    [InlineData("/api/version", ApiAuth.Kind.Slicer)]
    [InlineData("/api/files/local", ApiAuth.Kind.Slicer)]
    [InlineData("/api/v1/status", ApiAuth.Kind.Api)]
    [InlineData("/API/V1/print/stop", ApiAuth.Kind.Api)]
    [InlineData("/api/stream.mjpg", ApiAuth.Kind.Stream)]
    [InlineData("/api/stream.ts", ApiAuth.Kind.Stream)]
    [InlineData("/api/v10/status", ApiAuth.Kind.None)]
    [InlineData("/api/queue", ApiAuth.Kind.None)]
    [InlineData("/api/files", ApiAuth.Kind.None)]
    public void Classifies_paths(string path, ApiAuth.Kind kind) =>
        Assert.Equal(kind, ApiAuth.Classify(new PathString(path)));

    private static HttpRequest Request(string? bearer = null, string? apiKey = null, string? query = null)
    {
        var ctx = new DefaultHttpContext();
        if (bearer != null) ctx.Request.Headers.Authorization = "Bearer " + bearer;
        if (apiKey != null) ctx.Request.Headers["X-Api-Key"] = apiKey;
        if (query != null) ctx.Request.QueryString = new QueryString("?token=" + query);
        return ctx.Request;
    }

    [Fact]
    public void Bearer_header_wins() =>
        Assert.Equal("b", ApiAuth.PresentedToken(Request(bearer: "b", apiKey: "k", query: "q"), allowQuery: true));

    [Fact]
    public void X_Api_Key_is_accepted() =>
        Assert.Equal("k", ApiAuth.PresentedToken(Request(apiKey: "k"), allowQuery: false));

    [Fact]
    public void Query_token_only_where_allowed()
    {
        Assert.Equal("q", ApiAuth.PresentedToken(Request(query: "q"), allowQuery: true));
        Assert.Null(ApiAuth.PresentedToken(Request(query: "q"), allowQuery: false));
    }

    private static async Task<(int Status, bool NextCalled)> Run(string path, AppSettings settings, string? bearer = null, string? query = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        if (bearer != null) ctx.Request.Headers.Authorization = "Bearer " + bearer;
        if (query != null) ctx.Request.QueryString = new QueryString("?token=" + query);
        var called = false;
        await ApiAuth.Middleware(ctx, () => { called = true; return Task.CompletedTask; }, settings);
        return (ctx.Response.StatusCode, called);
    }

    [Fact]
    public async Task Api_rejects_without_configured_token()
    {
        var (status, next) = await Run("/api/v1/status", new AppSettings(), bearer: "anything");
        Assert.Equal(401, status);
        Assert.False(next);
    }

    [Fact]
    public async Task Api_accepts_the_right_token_and_rejects_the_slicer_key()
    {
        var settings = new AppSettings { ApiTokenHash = ApiKeys.Hash("api-token"), SlicerApiKeyHash = ApiKeys.Hash("slicer-key") };
        Assert.Equal((200, true), await Run("/api/v1/status", settings, bearer: "api-token"));
        Assert.Equal(401, (await Run("/api/v1/status", settings, bearer: "slicer-key")).Status);
    }

    [Fact]
    public async Task Stream_without_token_falls_through_to_cookie_login_but_bad_token_is_rejected()
    {
        var settings = new AppSettings { ApiTokenHash = ApiKeys.Hash("api-token") };
        Assert.Equal((200, true), await Run("/api/stream.mjpg", settings));
        Assert.Equal((200, true), await Run("/api/stream.mjpg", settings, query: "api-token"));
        Assert.Equal((401, false), await Run("/api/stream.mjpg", settings, query: "wrong"));
        Assert.Equal((200, true), await Run("/api/stream.ts", settings, query: "api-token"));
        Assert.Equal((401, false), await Run("/api/stream.ts", settings, query: "wrong"));
    }
}
