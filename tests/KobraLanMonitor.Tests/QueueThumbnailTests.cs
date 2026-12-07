using System.Text;
using KobraLanMonitor;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace KobraLanMonitor.Tests;

public class QueueThumbnailTests
{
    [Fact]
    public async Task Adding_a_job_does_not_render_and_the_background_renderer_does()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var printer = new PrinterProfile("thumbs-" + Guid.NewGuid().ToString("N")[..8], "Thumbs", "localhost");
        var settings = new AppSettings { Printers = [printer], ActivePrinterId = printer.Id };
        var state = new PrinterState();
        using var mqtt = new MqttMonitorService(state, settings, new ConfigurationBuilder().Build(), NullLogger<MqttMonitorService>.Instance);
        using var queue = new PrintQueueService(state, settings, mqtt, NullLogger<PrintQueueService>.Instance);

        var gcode = new StringBuilder("G90\nM83\n");
        for (var layer = 1; layer <= 5; layer++)
            gcode.Append($";LAYER_CHANGE\nG1 Z{layer * 0.2:0.0}\nG1 X0 Y0\nG1 X20 Y0 E1\nG1 X20 Y20 E1\nG1 X0 Y20 E1\nG1 X0 Y0 E1\n");
        using var content = new MemoryStream(Encoding.UTF8.GetBytes(gcode.ToString()));
        var job = await queue.AddForPrinterAsync(printer, "plain.gcode", content, limit.Token);
        try
        {
            // Not started yet: the render is only queued, and the thumbnail is reported as pending.
            Assert.Null(queue.Thumbnail(job.Id, out var pending));
            Assert.True(pending);

            await queue.StartAsync(limit.Token);
            await queue.RendersIdleAsync(limit.Token);

            var thumbnail = queue.Thumbnail(job.Id, out pending);
            Assert.False(pending);
            Assert.NotNull(thumbnail);
            Assert.Equal("image/png", thumbnail.Value.ContentType);
            Assert.True(new FileInfo(thumbnail.Value.Path).Length > 0);
            Assert.Null(queue.Thumbnail("no-such-job", out pending));
            Assert.False(pending);
        }
        finally
        {
            queue.Remove(job.Id);
            await queue.StopAsync(CancellationToken.None);
        }
    }
}
