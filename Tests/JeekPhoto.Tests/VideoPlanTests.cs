using JeekPhoto.Core.Library;
using JeekPhoto.Core.Media;

namespace JeekPhoto.Tests;

public class VideoPlanTests
{
    [Theory]
    [InlineData(MediaFormat.Mp4, "h264", "aac", VideoPlan.Direct)]
    [InlineData(MediaFormat.Mp4, "hevc", "aac", VideoPlan.Direct)]
    [InlineData(MediaFormat.Mp4, "h264", null, VideoPlan.Direct)]
    [InlineData(MediaFormat.Mov, "h264", "pcm_s16le", VideoPlan.Remux)]
    [InlineData(MediaFormat.Avi, "h264", "mp3", VideoPlan.Remux)]
    [InlineData(MediaFormat.Avi, "mjpeg", "pcm_u8", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mov, "mjpeg", "pcm_s16le", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mts, "h264", "ac3", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mpg, "mpeg2video", "mp2", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mpg, "h264", "aac", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mkv, "h264", "aac", VideoPlan.Remux)]
    [InlineData(MediaFormat.Webm, "vp9", "opus", VideoPlan.Remux)]
    [InlineData(MediaFormat.ThreeGp, "h263", "amr_nb", VideoPlan.Transcode)]
    [InlineData(MediaFormat.Mp4, null, "aac", VideoPlan.Transcode)]
    public void Picks_the_cheapest_playable_form(MediaFormat format, string? video, string? audio, VideoPlan expected) =>
        Assert.Equal(expected, VideoService.PlanFor(new MediaRecord
        {
            Format = (int)format,
            Kind = (int)MediaKind.Video,
            VideoCodec = video,
            AudioCodec = audio,
        }));
}
