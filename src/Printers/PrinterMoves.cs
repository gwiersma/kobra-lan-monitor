namespace Kobracharmer;

/// <summary>Manual movement, for the dashboard and Home Assistant alike: one move at a time, only
/// on the active, idle printer, and never during the camera calibration.</summary>
internal static class PrinterMoves
{
    /// <summary>An HTTP status and, unless it is 200, why the move did not happen.</summary>
    public record Outcome(int Status, string? Error)
    {
        public bool Ok => Status == StatusCodes.Status200OK;
    }

    /// <summary>axis: x, y or z with a distance of ±1, 5 or 10 mm; xy or z without one to home
    /// them; all without one to home X and Y, then Z.</summary>
    public static async Task<Outcome> RunAsync(MqttMonitorService mqtt, PrinterState state, AppSettings appSettings,
        string? printerId, string? axis, int? distanceMm)
    {
        var code = axis switch
        {
            "x" => 1,
            "y" => 2,
            "z" => 3,
            "xy" when distanceMm is null => 4,
            "all" when distanceMm is null => 5,
            _ => 0,
        };
        if (string.IsNullOrEmpty(printerId) || code == 0 || distanceMm is not (null or -10 or -5 or -1 or 1 or 5 or 10) ||
            code is 1 or 2 && distanceMm is null)
            return new(StatusCodes.Status400BadRequest, "Choose a printer, a valid axis and a supported step size.");

        if (printerId != appSettings.ActivePrinterId)
            return new(StatusCodes.Status409Conflict, "The active printer changed. Refresh the dashboard.");
        if (!state.CanMove)
            return new(StatusCodes.Status409Conflict, "Movement requires a connected, idle printer.");
        if (state.ChoreRunning || !mqtt.MotionLock.Wait(0))
            return new(StatusCodes.Status409Conflict, "Wait for the current movement to finish (or the camera calibration).");

        try
        {
            var moveType = distanceMm switch { null => 2, < 0 => 0, _ => 1 };
            var reply = code == 5
                ? await mqtt.SendHomeAllAsync(printerId)
                : await mqtt.SendAxisMoveAsync(printerId, code, moveType, Math.Abs(distanceMm ?? 0));
            if (reply == null)
                return new(StatusCodes.Status503ServiceUnavailable, "No movement confirmation. Check the printer before trying again.");
            if (!MqttMonitorService.MoveSucceeded(reply))
                return new(StatusCodes.Status409Conflict, distanceMm == null
                    ? "The printer declined homing."
                    : "The printer declined the move. Check homing and the travel limits.");
            return new(StatusCodes.Status200OK, null);
        }
        finally
        {
            mqtt.MotionLock.Release();
        }
    }
}
