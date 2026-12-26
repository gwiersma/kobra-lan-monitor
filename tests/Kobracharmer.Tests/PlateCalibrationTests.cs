using Kobracharmer;
using Xunit;

namespace Kobracharmer.Tests;

public class PlateCalibrationTests
{
    /// <summary>A printer whose plate travels from 0 to MaxZ. Move type RaiseType increases Z.</summary>
    private sealed class FakeRig(double z, double maxZ = 30, int raiseType = 1) : IPlateCalibrationRig
    {
        public double Z = z;
        public double MinZ;
        public readonly List<double> Pictures = [];
        public readonly List<(int Type, int Distance)> Moves = [];
        public Func<int, int, double>? Misbehave; // returns the actual change for a move, or NaN for normal
        public int StaleReports;
        public bool DeclineAll;
        public Action? OnCapture;
        private double _reported = z;

        public Task<double?> QueryZAsync(CancellationToken ct)
        {
            if (StaleReports > 0) StaleReports--;
            else _reported = Z;
            return Task.FromResult<double?>(_reported);
        }

        public Task<AxisMoveOutcome> MoveZAsync(int moveType, int distanceMm, CancellationToken ct)
        {
            Moves.Add((moveType, distanceMm));
            if (DeclineAll) return Task.FromResult(AxisMoveOutcome.Declined);
            var change = (moveType == raiseType ? 1 : -1) * distanceMm;
            if (Misbehave?.Invoke(moveType, distanceMm) is { } actual && !double.IsNaN(actual)) change = (int)actual;
            var target = Z + change;
            if (target < MinZ || target > maxZ) return Task.FromResult(AxisMoveOutcome.Declined);
            Z = target;
            return Task.FromResult(AxisMoveOutcome.Done);
        }

        public Task<bool> CaptureAsync(double z, CancellationToken ct)
        {
            Assert.Equal(Z, z);
            Pictures.Add(z);
            OnCapture?.Invoke();
            return Task.FromResult(true);
        }
    }

    private static PlateCalibration Calibration(FakeRig rig) => new(rig, delay: (_, _) => Task.CompletedTask);

    [Fact]
    public async Task Takes_a_picture_every_step_from_near_the_nozzle_to_the_end_of_travel_and_moves_back()
    {
        var rig = new FakeRig(z: 12.3, maxZ: 30.5);
        var result = await Calibration(rig).RunAsync(CancellationToken.None);

        Assert.Equal(12.3, rig.Z, 3);
        Assert.True(result.Returned);
        Assert.Equal(2.3, result.MinZ, 3);
        Assert.Equal(30.3, result.MaxZ, 3);
        Assert.Equal(29, result.Count);
        var expected = Enumerable.Range(0, 29).Select(i => 2.3 + i * PlateCalibration.StepMm).ToArray();
        Assert.Equal(expected, rig.Pictures, (a, b) => Math.Abs(a - b) < 1e-6);
        Assert.All(rig.Moves, move => Assert.Contains(move.Distance, new[] { 1, 5, 10 }));
    }

    [Theory]   // Kobra S1, X, S1 Max, 3 Max (#187)
    [InlineData(250)]
    [InlineData(260)]
    [InlineData(350)]
    [InlineData(500)]
    public async Task Covers_the_whole_height_of_every_printer_size(int height)
    {
        var rig = new FakeRig(z: height / 2, maxZ: height);
        var result = await Calibration(rig).RunAsync(CancellationToken.None);
        Assert.Equal((2, height, height - 1, true), (result.MinZ, result.MaxZ, result.Count, result.Returned));
    }

    [Fact]
    public async Task Learns_which_move_type_lowers_the_plate()
    {
        var rig = new FakeRig(z: 8, maxZ: 12, raiseType: 0);
        var result = await Calibration(rig).RunAsync(CancellationToken.None);
        Assert.Equal(2, result.MinZ, 3);
        Assert.Equal(12, result.MaxZ, 3);
        Assert.Equal(8, rig.Z, 3);
    }

    [Fact]
    public async Task Starting_at_the_end_of_travel_tries_the_other_direction()
    {
        var rig = new FakeRig(z: 20, maxZ: 20);
        var result = await Calibration(rig).RunAsync(CancellationToken.None);
        Assert.Equal(2, result.MinZ, 3);
        Assert.Equal(20, result.MaxZ, 3);
        Assert.Equal(20, rig.Z, 3);
    }

    [Fact]
    public async Task Goes_as_close_to_the_upper_limit_as_the_printer_allows()
    {
        // The printer refuses to bring the plate above Z 4.
        var rig = new FakeRig(z: 30.6, maxZ: 40) { MinZ = 4 };
        var result = await Calibration(rig).RunAsync(CancellationToken.None);
        Assert.Equal(4.6, result.MinZ, 3);
        Assert.Equal(30.6, rig.Z, 3);
    }

    [Fact]
    public async Task A_printer_that_declines_every_move_stops_the_calibration()
    {
        var rig = new FakeRig(z: 20) { DeclineAll = true };
        await Assert.ThrowsAsync<PlateCalibrationException>(() => Calibration(rig).RunAsync(CancellationToken.None));
        Assert.Empty(rig.Pictures);
        Assert.Equal(2, rig.Moves.Count);
    }

    [Fact]
    public async Task A_move_of_the_wrong_size_stops_everything()
    {
        var rig = new FakeRig(z: 20, maxZ: 40);
        rig.Misbehave = (_, distance) => distance == 10 ? -3 : double.NaN;
        await Assert.ThrowsAsync<PlateCalibrationException>(() => Calibration(rig).RunAsync(CancellationToken.None));
        Assert.Equal(10, rig.Moves.Last().Distance);
        Assert.Empty(rig.Pictures);
    }

    [Fact]
    public async Task A_late_height_report_is_asked_again()
    {
        var rig = new FakeRig(z: 5, maxZ: 8) { StaleReports = 1 };
        var result = await Calibration(rig).RunAsync(CancellationToken.None);
        Assert.Equal(2, result.MinZ, 3);
        Assert.Equal(8, result.MaxZ, 3);
    }

    [Fact]
    public async Task Without_a_height_report_nothing_moves()
    {
        var rig = new NoHeightRig();
        await Assert.ThrowsAsync<PlateCalibrationException>(() => new PlateCalibration(rig).RunAsync(CancellationToken.None));
        Assert.False(rig.Moved);
    }

    [Fact]
    public async Task Cancelling_stops_between_pictures()
    {
        using var cancel = new CancellationTokenSource();
        var rig = new FakeRig(z: 2, maxZ: 50);
        rig.OnCapture = () => { if (rig.Pictures.Count == 3) cancel.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Calibration(rig).RunAsync(cancel.Token));
        Assert.Equal(3, rig.Pictures.Count);
    }

    private sealed class NoHeightRig : IPlateCalibrationRig
    {
        public bool Moved;
        public Task<double?> QueryZAsync(CancellationToken ct) => Task.FromResult<double?>(null);
        public Task<AxisMoveOutcome> MoveZAsync(int moveType, int distanceMm, CancellationToken ct)
        {
            Moved = true;
            return Task.FromResult(AxisMoveOutcome.Done);
        }
        public Task<bool> CaptureAsync(double z, CancellationToken ct) => Task.FromResult(true);
    }
}
