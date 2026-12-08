using System.Text.Json;
using KobraLanMonitor;
using Xunit;

namespace KobraLanMonitor.Tests;

public class PrintStartOptionsTests
{
    [Fact]
    public void Nothing_set_sends_nothing()
    {
        Assert.Null(PrintStartOptions.ForPrintStart(null, null));
        Assert.Null(PrintStartOptions.ForPrintStart(new(), new()));
        Assert.True(new PrintStartOptions().IsEmpty);
        Assert.False(new PrintStartOptions(FlowCalibration: false).IsEmpty);
    }

    [Fact]
    public void Job_options_win_and_unset_ones_come_from_the_printer()
    {
        var defaults = new PrintStartOptions(AutoLeveling: true, DryFirst: true);
        var job = new PrintStartOptions(AutoLeveling: false, FlowCalibration: true);
        Assert.Equal(new Dictionary<string, int> { ["auto_leveling"] = 0, ["flow_calibration"] = 1, ["dry_mode"] = 2 },
            PrintStartOptions.ForPrintStart(job, defaults));
        Assert.Equal(new Dictionary<string, int> { ["vibration_compensation"] = 1, ["dry_mode"] = 0 },
            PrintStartOptions.ForPrintStart(new(VibrationCompensation: true, DryFirst: false), null));
    }

    [Fact]
    public void Print_start_message_carries_task_settings_only_when_set()
    {
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1660201929871);
        var id = Guid.NewGuid();
        using var without = JsonDocument.Parse(MqttMonitorService.PrintStartPayload("a.gcode", "/", null, at, id));
        Assert.False(without.RootElement.GetProperty("data").TryGetProperty("task_settings", out _));

        var settings = PrintStartOptions.ForPrintStart(new(AutoLeveling: true, DryFirst: true), null);
        using var with = JsonDocument.Parse(MqttMonitorService.PrintStartPayload("a.gcode", "/", null, at, id, settings));
        Assert.Equal("""{"auto_leveling":1,"dry_mode":2}""", with.RootElement.GetProperty("data").GetProperty("task_settings").GetRawText());
    }

    [Fact]
    public void Settings_round_trip_through_json()
    {
        var job = new QueueJob { Id = "a", PrinterId = "p", FileName = "a.gcode", StartOptions = new(FlowCalibration: true) };
        var copy = JsonSerializer.Deserialize<QueueJob>(JsonSerializer.Serialize(job))!;
        Assert.Equal(job.StartOptions, copy.StartOptions);
    }

    [Fact]
    public void Drying_choices_override_the_printer_default_as_a_group()
    {
        var defaults = new PrintStartOptions(DryFirst: true);
        var during = new PrintStartOptions(DryDuring: true).Over(defaults);
        Assert.True(during.DryDuring);
        Assert.Null(during.DryFirst);
        Assert.Equal(0, during.ToTaskSettings()!["dry_mode"]);

        var before = new PrintStartOptions(DryFirst: true).Over(during);
        Assert.Null(before.DryDuring);
        Assert.Equal(2, before.ToTaskSettings()!["dry_mode"]);
        Assert.Equal(0, new PrintStartOptions(DryFirst: false).Over(during).ToTaskSettings()!["dry_mode"]);
    }
}
