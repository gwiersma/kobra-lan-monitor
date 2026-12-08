using System.Text.Json.Serialization;

namespace KobraLanMonitor;

/// <summary>
/// What the printer does before a print starts (#57), sent as print/start data.task_settings.
/// Null means "not set": it isn't sent, and the printer does what it does by default. Per job,
/// falling back to the printer's defaults per option.
///
/// Format from community captures, not verified on a printer here: Kobralink docs/protocol.md and
/// Rinkhals docs/firmware/mqtt.md show task_settings {auto_leveling 0|1, vibration_compensation
/// 0|1, flow_calibration 0|1, dry_mode 0|2 (2 = dry in the ACE, then print)}.
/// </summary>
public record PrintStartOptions(
    bool? AutoLeveling = null,
    bool? VibrationCompensation = null,
    bool? FlowCalibration = null,
    bool? DryFirst = null,
    bool? DryDuring = null)
{
    [JsonIgnore]
    public bool IsEmpty => this == new PrintStartOptions();

    /// <summary>These options, with the unset ones taken from <paramref name="defaults"/>.</summary>
    public PrintStartOptions Over(PrintStartOptions? defaults)
    {
        // Drying is a single choice. An explicit job choice overrides either printer default.
        var drying = DryFirst.HasValue || DryDuring.HasValue ? this : defaults;
        return new(AutoLeveling ?? defaults?.AutoLeveling,
            VibrationCompensation ?? defaults?.VibrationCompensation,
            FlowCalibration ?? defaults?.FlowCalibration, drying?.DryFirst, drying?.DryDuring);
    }

    /// <summary>The task_settings object, holding only the options that are set; null when none is.</summary>
    public Dictionary<string, int>? ToTaskSettings()
    {
        var settings = new Dictionary<string, int>();
        if (AutoLeveling is { } leveling) settings["auto_leveling"] = leveling ? 1 : 0;
        if (VibrationCompensation is { } vibration) settings["vibration_compensation"] = vibration ? 1 : 0;
        if (FlowCalibration is { } flow) settings["flow_calibration"] = flow ? 1 : 0;
        if (DryDuring == true) settings["dry_mode"] = 0; // the queue starts a dryer cycle once the print is running
        else if (DryFirst.HasValue || DryDuring.HasValue) settings["dry_mode"] = DryFirst == true ? 2 : 0;
        return settings.Count == 0 ? null : settings;
    }

    /// <summary>The task_settings for a job on a printer, or null to send none (the old behaviour).</summary>
    public static Dictionary<string, int>? ForPrintStart(PrintStartOptions? job, PrintStartOptions? printerDefaults) =>
        (job ?? new PrintStartOptions()).Over(printerDefaults).ToTaskSettings();
}
