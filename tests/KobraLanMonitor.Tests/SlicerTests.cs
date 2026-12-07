using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using KobraLanMonitor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KobraLanMonitor.Tests;

public class SlicerTests
{
    [Fact]
    public async Task Slice_jobs_wait_one_at_a_time_and_remove_workspace_after_timeout()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limit.Token;
        var printer = new PrinterProfile("test-printer", "Test printer", "localhost");
        var settings = new AppSettings { Printers = [printer], ActivePrinterId = printer.Id };
        var configuration = new ConfigurationManager { ["Slicer:Url"] = "http://slicer", ["Slicer:Enabled"] = "true", ["Slicer:TimeoutSeconds"] = "42" };
        var printerState = new PrinterState();
        using var mqtt = new MqttMonitorService(printerState, settings, configuration, NullLogger<MqttMonitorService>.Instance);
        using var queue = new PrintQueueService(printerState, settings, mqtt, NullLogger<PrintQueueService>.Instance);
        using var handler = new ControlledSidecar();
        var slicer = new SlicerClient(new TestClients(handler), configuration);
        using var jobs = new SliceJobs(slicer, settings, queue, NullLogger<SliceJobs>.Instance);
        var existingWorkspaces = Directory.GetDirectories(Path.GetTempPath(), "kobra-slice-*").ToHashSet();

        try
        {
            using var model = new MemoryStream([1, 2, 3]);
            var first = await jobs.SubmitAsync(printer, "first.stl", model, null, ct);
            model.Position = 0;
            var second = await jobs.SubmitAsync(printer, "second.stl", model, null, ct);
            Assert.NotNull(first);
            Assert.NotNull(second);
            var workspaces = Directory.GetDirectories(Path.GetTempPath(), "kobra-slice-*").Except(existingWorkspaces).ToArray();
            Assert.Equal(2, workspaces.Length);
            Assert.All(jobs.ForPrinter(printer.Id), job => Assert.Equal("waiting", job.Status));

            await jobs.StartAsync(ct);
            await handler.FirstStarted.Task.WaitAsync(ct);
            Assert.Equal("slicing", jobs.ForPrinter(printer.Id).Single(job => job.Id == first.Id).Status);
            Assert.Equal("waiting", jobs.ForPrinter(printer.Id).Single(job => job.Id == second.Id).Status);

            handler.ReleaseFirst.SetResult();
            SliceJob[] status;
            do
            {
                await Task.Delay(10, ct);
                status = jobs.ForPrinter(printer.Id);
            } while (status.Any(job => job.Status != "failed"));

            Assert.Equal("Slicing timed out after 42 seconds.", status.Single(job => job.Id == first.Id).Error);
            Assert.Equal("The model is invalid.", status.Single(job => job.Id == second.Id).Error);
            Assert.All(workspaces, workspace => Assert.False(Directory.Exists(workspace)));
            Assert.Equal(2, handler.Calls);
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(null, Architecture.X64, true)]
    [InlineData("auto", Architecture.X64, true)]
    [InlineData("auto", Architecture.Arm64, true)]
    [InlineData(null, Architecture.Arm, false)]
    [InlineData("true", Architecture.Arm, true)]
    [InlineData("TRUE", Architecture.Arm, true)]
    [InlineData("false", Architecture.X64, false)]
    [InlineData("false", Architecture.Arm64, false)]
    public void Slicer_is_on_for_amd64_and_arm64_unless_configured(string? setting, Architecture architecture, bool enabled) =>
        Assert.Equal(enabled, SlicerClient.IsEnabled(setting, architecture));

    [Fact]
    public async Task Slicer_is_unavailable_when_disabled()
    {
        var configuration = new ConfigurationManager { ["Slicer:Url"] = "http://slicer", ["Slicer:Enabled"] = "false" };
        using var handler = new ControlledSidecar();
        var slicer = new SlicerClient(new TestClients(handler), configuration);
        Assert.Null(await slicer.InfoAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void Custom_profile_cannot_set_post_processing_scripts()
    {
        using var template = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"post_process":[]},"filament":{"name":"PLA"}}""");
        using var empty = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"post_process":[]},"filament":{"name":"PLA"}}""");
        using var blank = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"post_process":[""]},"filament":{"name":"PLA"}}""");
        using var script = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"post_process":["/usr/bin/touch /tmp/x"]},"filament":{"name":"PLA"}}""");
        Assert.Null(SliceProfiles.Validate(empty.RootElement, template.RootElement));
        Assert.Null(SliceProfiles.Validate(blank.RootElement, template.RootElement));
        Assert.Contains("post_process", SliceProfiles.Validate(script.RootElement, template.RootElement));
    }

    [Fact]
    public void Custom_profile_can_be_saved_reopened_and_updated()
    {
        using var template = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"layer_height":"0.2"},"filament":{"name":"PLA"}}""");
        using var changed = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"layer_height":"0.16"},"filament":{"name":"PLA"}}""");
        using var invalid = JsonDocument.Parse("""{"machine":{"name":"Kobra"},"process":{"layer_height":0.16},"filament":{"name":"PLA"}}""");
        Assert.Null(SliceProfiles.Validate(changed.RootElement, template.RootElement));
        Assert.Contains("process.layer_height", SliceProfiles.Validate(invalid.RootElement, template.RootElement));

        var directory = Directory.CreateTempSubdirectory("kobra-presets-test-");
        try
        {
            var store = new SliceProfiles(directory.FullName);
            var saved = store.Save(null, "Fine", changed.RootElement);
            Assert.NotNull(saved);
            store = new SliceProfiles(directory.FullName);
            var reopened = Assert.Single(store.List());
            Assert.Equal(saved.Id, reopened.Id);
            Assert.Equal("0.16", reopened.Settings.GetProperty("process").GetProperty("layer_height").GetString());
            Assert.Equal("Quality", store.Save(saved.Id, "Quality", changed.RootElement)?.Name);
            Assert.True(store.Delete(saved.Id));
            Assert.Null(store.Find(saved.Id));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Reads_the_printer_model_and_plate_names_from_project_settings()
    {
        using var stream = MakeArchive(
            ("Metadata/project_settings.config", """{"printer_model":"Anycubic Kobra 3 Max"}"""),
            ("Metadata/model_settings.config", """
                <config>
                  <plate><metadata key="plater_name" value="Bracket" /></plate>
                  <plate><metadata key="plater_name" value="" /></plate>
                </config>
                """));

        var project = SlicerArchive.ReadProject(stream);

        Assert.Equal("Anycubic Kobra 3 Max", project.PrinterModel);
        Assert.Equal(new ProjectPlate[] { new(1, "Bracket"), new(2, "Plate 2") }, project.Plates);
    }

    [Fact]
    public void Sliced_archive_indexes_gcode_in_plate_order_and_provides_unique_names()
    {
        using var stream = MakeArchive(
            ("Metadata/plate_10.gcode", "G28"),
            ("Metadata/plate_2.gcode", "G29"),
            ("Metadata/plate_2.gcode.md5", "ignored"));
        using var archive = new ZipArchive(stream);

        Assert.Equal(new[] { 2, 10 }, SlicerArchive.ReadGcode(archive).Keys.ToArray());
        Assert.Equal("Parts - Plate 2.gcode", SlicerArchive.GcodeName("Parts.GCODE.3MF", 2));
        Assert.Equal("Parts.gcode", SlicerArchive.GcodeName("Parts.GCODE.3MF"));
    }

    [Fact]
    public void Rejects_ambiguous_plate_numbers_and_mesh_only_archives()
    {
        using var stream = MakeArchive(
            ("Metadata/plate_1.gcode", "G28"),
            ("Metadata/plate_01.gcode", "G29"));
        using var archive = new ZipArchive(stream);

        Assert.Throws<InvalidDataException>(() => SlicerArchive.ReadGcode(archive));
        using var mesh = MakeArchive(("3D/3dmodel.model", "<model/>"));
        Assert.Throws<InvalidDataException>(() => SlicerArchive.ReadProject(mesh));
    }

    private static MemoryStream MakeArchive(params (string Name, string Content)[] files)
    {
        var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in files)
            {
                using var writer = new StreamWriter(archive.CreateEntry(file.Name).Open());
                writer.Write(file.Content);
            }
        }
        stream.Position = 0;
        return stream;
    }

    private sealed class TestClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class ControlledSidecar : HttpMessageHandler
    {
        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (++Calls == 1)
            {
                Assert.Equal("42", Assert.Single(request.Headers.GetValues("X-Slice-Timeout")));
                FirstStarted.SetResult();
                await ReleaseFirst.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }
            return new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            {
                Content = JsonContent.Create(new { error = "The model is invalid." }),
            };
        }
    }
}
