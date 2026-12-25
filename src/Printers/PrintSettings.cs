namespace Kobracharmer;

/// <summary>New target temperatures (°C), fan speed (%) and print speed (1 silent, 2 standard, 3 sport); null leaves one as it is.</summary>
internal record PrintSettings(int? Nozzle = null, int? Bed = null, int? Fan = null, int? SpeedMode = null)
{
    public bool IsEmpty => this == new PrintSettings();

    /// <summary>Whether the printer reports these values.</summary>
    public bool MatchedBy(PrinterState state) =>
        (Nozzle == null || Nozzle == state.NozzleTargetTemp) && (Bed == null || Bed == state.BedTargetTemp) &&
        (Fan == null || Fan == state.FanSpeedPct) && (SpeedMode == null || SpeedMode == state.PrintSpeedMode);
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
