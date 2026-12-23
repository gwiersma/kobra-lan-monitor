using Xunit;

namespace Kobracharmer.Tests;

public class PlateWatchTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 20, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double seconds) => Start.AddSeconds(seconds);

    [Fact]
    public void Without_continuing_automatically_it_looks_once_and_never_confirms()
    {
        var watch = new PlateWatch(Start);
        Assert.False(watch.Due(At(10), autoConfirm: false, jobWaiting: true));
        Assert.True(watch.Due(At(15), autoConfirm: false, jobWaiting: true));
        Assert.False(watch.Record(PlateCheckResult.Empty, At(20), autoConfirm: false));
        Assert.False(watch.Due(At(600), autoConfirm: false, jobWaiting: true));
    }

    [Fact]
    public void It_keeps_looking_until_the_plate_is_empty_twice_in_a_row()
    {
        var watch = new PlateWatch(Start);
        Assert.False(watch.Record(PlateCheckResult.Object, At(20), true));
        Assert.False(watch.Due(At(60), true, true));
        Assert.True(watch.Due(At(80), true, true));
        Assert.False(watch.Record(PlateCheckResult.Empty, At(80), true));
        Assert.False(watch.Record(PlateCheckResult.Object, At(140), true)); // someone is still busy
        Assert.False(watch.Record(PlateCheckResult.Empty, At(200), true));
        Assert.True(watch.Record(PlateCheckResult.Empty, At(260), true));
    }

    [Fact]
    public void A_failed_picture_breaks_the_row()
    {
        var watch = new PlateWatch(Start);
        Assert.False(watch.Record(PlateCheckResult.Empty, At(20), true));
        Assert.False(watch.Record(PlateCheckResult.Unknown, At(80), true));
        Assert.False(watch.Record(PlateCheckResult.Empty, At(140), true));
    }

    [Fact]
    public void Without_a_waiting_job_the_camera_rests_and_an_old_picture_does_not_count()
    {
        var watch = new PlateWatch(Start);
        Assert.False(watch.Record(PlateCheckResult.Empty, At(20), true));
        Assert.False(watch.Due(At(3600), true, jobWaiting: false));
        Assert.True(watch.Due(At(3600), true, jobWaiting: true));
        Assert.False(watch.Record(PlateCheckResult.Empty, At(3600), true));
        Assert.True(watch.Record(PlateCheckResult.Empty, At(3660), true));
    }
}
