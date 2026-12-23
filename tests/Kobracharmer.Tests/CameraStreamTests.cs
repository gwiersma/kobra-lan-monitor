using Xunit;

namespace Kobracharmer.Tests;

public class CameraStreamTests
{
    [Fact]
    public void The_printers_own_video_goes_through_untouched()
    {
        var options = string.Join(' ', CameraStreamHandler.OutputOptions(video: true, networkCamera: false, rotationDeg: 0));
        Assert.Contains("-c:v copy", options);
        Assert.Contains("-f mpegts", options);
        Assert.DoesNotContain("-vf", options);
    }

    [Theory]
    [InlineData(false, 90)] // a rotated picture has to be drawn again
    [InlineData(true, 0)]   // a network camera can be H.265
    public void Other_video_is_encoded_as_h264(bool networkCamera, int rotation)
    {
        var options = string.Join(' ', CameraStreamHandler.OutputOptions(video: true, networkCamera, rotation));
        Assert.Contains("-c:v libx264", options);
        Assert.Equal(rotation != 0, options.Contains("-vf transpose=1"));
    }

    [Fact]
    public void The_dashboard_still_gets_jpegs() =>
        Assert.Equal("-vf transpose=2 -f mjpeg -q:v 5 -r 10 pipe:1",
            string.Join(' ', CameraStreamHandler.OutputOptions(video: false, networkCamera: false, rotationDeg: 270)));
}
