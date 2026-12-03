using TwitchPlexTuner.Services;

namespace TwitchPlexTuner.Tests;

public class PassiveVodBackfillServiceTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("not-a-number", null)]
    [InlineData("0", null)]
    [InlineData("-1", null)]
    [InlineData("1", 1)]
    [InlineData("6", 6)]
    [InlineData("24", 24)]
    public void ParseBackfillIntervalHours_RequiresPositiveWholeHours(string? setting, int? expected)
    {
        Assert.Equal(expected, PassiveVodBackfillService.ParseBackfillIntervalHours(setting));
    }

    [Theory]
    [InlineData("matroska", "av1", 720, "recording.mkv", true)]
    [InlineData("matroska,webm", "h264", 720, "recording.mkv", true)]
    [InlineData("matroska", "h264", 1080, "recording.mkv", false)]
    [InlineData("matroska", "hevc", 720, "recording.mkv", false)]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "av1", 720, "recording.mkv", false)]
    [InlineData("matroska", "av1", 720, "recording.ts", false)]
    public void IsDesiredMedia_RequiresVerifiedMatroskaAv1OrH264At720p(
        string formatName,
        string videoCodec,
        int height,
        string path,
        bool expected)
    {
        var media = new PassiveVodBackfillService.MediaInfo(formatName, videoCodec, height);

        Assert.Equal(expected, PassiveVodBackfillService.IsDesiredMedia(media, path));
    }

    [Fact]
    public void MatroskaFileWithWrongExtension_HasValidContentPropertiesForRepairRename()
    {
        var media = new PassiveVodBackfillService.MediaInfo("matroska,webm", "av1", 720);

        Assert.True(PassiveVodBackfillService.HasDesiredMediaProperties(media));
        Assert.False(PassiveVodBackfillService.IsDesiredMedia(media, "recording.mov"));
    }

    [Theory]
    [InlineData("Title: <stream>?", "Title_ _stream__")]
    [InlineData("  trailing. ", "trailing")]
    [InlineData("CON", "_CON")]
    public void SanitizeFilename_ProducesFilesystemSafeNames(string value, string expected)
    {
        Assert.Equal(expected, PassiveVodBackfillService.SanitizeFilename(value, 120));
    }
}
