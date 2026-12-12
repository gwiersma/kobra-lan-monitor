namespace KobraLanMonitor;

public enum AxisMoveOutcome { Done, Declined, NoReply }

/// <summary>The printer and camera as the calibration uses them. The real one is in
/// <see cref="PlateCheckService"/>; tests use a fake printer.</summary>
internal interface IPlateCalibrationRig
{
    /// <summary>The plate height Z in mm, or null when the printer does not answer.</summary>
    Task<double?> QueryZAsync(CancellationToken ct);

    /// <summary>A relative Z move: move type 1 or 0 (the printer's two directions) by whole mm.</summary>
    Task<AxisMoveOutcome> MoveZAsync(int moveType, int distanceMm, CancellationToken ct);

    /// <summary>Takes and keeps a picture of the empty plate at this height. False when the camera gave none.</summary>
    Task<bool> CaptureAsync(double z, CancellationToken ct);
}

public sealed class PlateCalibrationException(string message) : Exception(message);

public record PlateCalibrationResult(double MinZ, double MaxZ, int Count, bool Returned, double FinalZ);

/// <summary>
/// Moves the empty plate through its whole height and takes a picture of it every
/// <see cref="StepMm"/> mm, so a later check finds a picture of the empty plate taken at the
/// height where the print ended.
///
/// The plate must be empty: it first goes up to <see cref="LowestZ"/> (close to the nozzle), then
/// down step by step until the printer reaches its limit, then back to where it started. Every
/// move is checked against the height the printer reports; anything unexpected stops it. Only
/// the move sizes the dashboard already uses (1, 5 and 10 mm) are sent.
/// </summary>
internal sealed class PlateCalibration(IPlateCalibrationRig rig, Action<string, double?, int>? progress = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    /// <summary>The highest the plate goes, in mm from the nozzle.</summary>
    public const double LowestZ = 2.0;
    // The plate moves about 0.6 to 2 pixels per mm in the detailed picture (measured on an S1 Max).
    // A 1 mm step leaves a check at most 0.5 mm, about a pixel, from a picture, well within the
    // shift the comparison allows (PlateComparison.NearShift).
    public const int StepMm = 1;
    public const int MaxPictures = 600;
    private const double HighestZ = 1000;
    private const double Tolerance = 0.3;
    private static readonly int[] Distances = [10, 5, 1];

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private int _raiseZ = 1; // the move type that increases Z (lowers the plate)
    private double _z;
    private int _count;

    private enum Move { Moved, Limit }

    public async Task<PlateCalibrationResult> RunAsync(CancellationToken ct)
    {
        _z = await rig.QueryZAsync(ct) ?? throw new PlateCalibrationException(
            "The printer did not report the plate height. Home the printer and try again.");
        var start = _z;

        Report("Checking the direction");
        await LearnDirectionAsync(ct);

        Report("Moving the plate up");
        await MoveTowardsAsync(LowestZ, ct, stopAtLimit: true);

        double minZ = _z, maxZ = _z;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Report("Taking pictures");
            if (!await rig.CaptureAsync(_z, ct) && !await rig.CaptureAsync(_z, ct))
                throw new PlateCalibrationException(FormattableString.Invariant(
                    $"The camera gave no picture at Z {_z:0.#} mm."));
            _count++;
            minZ = Math.Min(minZ, _z);
            maxZ = Math.Max(maxZ, _z);
            if (_count >= MaxPictures || _z >= HighestZ) break;

            var reachedEnd = false;
            for (var i = 0; i < StepMm && !reachedEnd; i++)
                reachedEnd = await MoveAsync(1, ct) == Move.Limit;
            if (reachedEnd) break;
        }

        Report("Moving the plate back");
        var returned = true;
        try
        {
            await MoveTowardsAsync(start, ct, stopAtLimit: false);
        }
        catch (PlateCalibrationException)
        {
            returned = false;
        }
        Report("Done");
        return new(minZ, maxZ, _count, returned, _z);
    }

    // Which of the printer's two move types lowers the plate (increases Z). With an empty plate
    // either direction is safe; a 1 mm move shows it.
    private async Task LearnDirectionAsync(CancellationToken ct)
    {
        foreach (var moveType in new[] { 1, 0 })
        {
            var before = _z;
            var outcome = await rig.MoveZAsync(moveType, 1, ct);
            if (outcome == AxisMoveOutcome.NoReply) throw NoReply();
            if (outcome == AxisMoveOutcome.Declined) continue;

            var moved = await MovedAsync(before, m => Math.Abs(Math.Abs(m) - 1) <= Tolerance, ct);
            if (Math.Abs(moved - 1) <= Tolerance) _raiseZ = moveType;
            else if (Math.Abs(moved + 1) <= Tolerance) _raiseZ = 1 - moveType;
            else if (Math.Abs(moved) <= Tolerance) continue; // at the end of travel in this direction
            else throw Unexpected(1, moved);
            return;
        }
        throw new PlateCalibrationException("The printer declined to move the plate. Home the printer and try again.");
    }

    private async Task MoveTowardsAsync(double target, CancellationToken ct, bool stopAtLimit)
    {
        var largest = Distances[0];
        for (var moves = 0; Math.Abs(target - _z) >= 1; moves++)
        {
            if (moves > 400) throw new PlateCalibrationException("The plate did not reach its height.");
            var gap = Math.Abs(target - _z);
            var distance = Distances.First(d => d <= gap && d <= largest);
            if (await MoveAsync(Math.Sign(target - _z) * distance, ct) == Move.Moved) continue;
            // Near the end of travel a smaller move may still fit.
            if (distance > 1)
            {
                largest = Distances.First(d => d < distance);
                continue;
            }
            if (stopAtLimit) return;
            throw new PlateCalibrationException(FormattableString.Invariant($"The plate stopped at Z {_z:0.#} mm."));
        }
    }

    // A move by whole mm, positive = increase Z. Limit when the printer declines it or the plate
    // did not move (the end of its travel).
    private async Task<Move> MoveAsync(int millimetres, CancellationToken ct)
    {
        var before = _z;
        var moveType = millimetres > 0 ? _raiseZ : 1 - _raiseZ;
        var outcome = await rig.MoveZAsync(moveType, Math.Abs(millimetres), ct);
        if (outcome == AxisMoveOutcome.NoReply) throw NoReply();
        if (outcome == AxisMoveOutcome.Declined) return Move.Limit;

        var moved = await MovedAsync(before, m => Math.Abs(m - millimetres) <= Tolerance, ct);
        if (Math.Abs(moved - millimetres) <= Tolerance) return Move.Moved;
        // Accepted but not moved: the end of travel. Any other amount is unexpected.
        if (Math.Abs(moved) <= Tolerance) return Move.Limit;
        throw Unexpected(millimetres, moved);
    }

    // How far Z changed since before. The report can lag behind a finished move, so an answer
    // that is not the expected one is asked again once, a second later.
    private async Task<double> MovedAsync(double before, Func<double, bool> expected, CancellationToken ct)
    {
        var z = await rig.QueryZAsync(ct);
        if (z is not { } first || !expected(first - before))
        {
            await _delay(TimeSpan.FromSeconds(1), ct);
            z = await rig.QueryZAsync(ct) ?? throw new PlateCalibrationException(
                "The printer did not report the plate height after a move.");
        }
        _z = z.Value;
        return _z - before;
    }

    private void Report(string phase) => progress?.Invoke(phase, _z, _count);

    private static PlateCalibrationException NoReply() =>
        new("The printer did not confirm a move. Check the printer before trying again.");

    private PlateCalibrationException Unexpected(int expected, double moved) => new(FormattableString.Invariant(
        $"The plate moved {moved:0.##} mm instead of {expected} mm (now at Z {_z:0.#} mm). Calibration stopped."));
}
