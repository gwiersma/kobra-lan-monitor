namespace Kobracharmer;

/// <summary>New target temperatures (°C), fan speeds (%) and print speed (1 silent, 2 standard, 3 sport); null leaves one as it is.</summary>
internal record PrintSettings(int? Nozzle = null, int? Bed = null, int? Fan = null, int? SpeedMode = null,
    int? AuxFan = null, int? BoxFan = null)
{
    public bool IsEmpty => this == new PrintSettings();

    /// <summary>The fans to change, as the printer names and counts them.</summary>
    public IEnumerable<(string Name, int Value)> Fans(PrinterState state)
    {
        if (Fan is { } fan) yield return ("fan_speed_pct", fan);
        if (AuxFan is { } aux) yield return ("aux_fan_speed_pct", aux);
        if (BoxFan is { } box) yield return ("box_fan_level", state.BoxFanValue(box));
    }

    /// <summary>Whether the printer reports these values.</summary>
    public bool MatchedBy(PrinterState state) =>
        (Nozzle == null || Nozzle == state.NozzleTargetTemp) && (Bed == null || Bed == state.BedTargetTemp) &&
        (Fan == null || Fan == state.FanSpeedPct) &&
        (AuxFan == null || AuxFan == state.AuxFanSpeedPct) && (BoxFan == null || state.BoxFanValue(BoxFan.Value) == state.BoxFanLevel) && (SpeedMode == null || SpeedMode == state.PrintSpeedMode);
}

internal enum PrintSettingsOutcome { Confirmed, Refused, Unconfirmed, NoPrint, NotConnected }

internal static class PrintSettingsResults
{
    public static IResult ToResult(this PrintSettingsOutcome outcome) => outcome switch
    {
        PrintSettingsOutcome.Confirmed => Results.Ok(new { ok = true, confirmed = true }),
        PrintSettingsOutcome.Refused => Results.Conflict(new { error = "The printer refused the change." }),
        PrintSettingsOutcome.NoPrint => Results.Conflict(new { error = "The print speed can only be changed during a print." }),
        PrintSettingsOutcome.Unconfirmed => Results.Json(new { error = "Sent, but the printer did not confirm the change." },
            statusCode: StatusCodes.Status504GatewayTimeout),
        _ => Results.StatusCode(StatusCodes.Status503ServiceUnavailable),
    };
}
