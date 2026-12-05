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
    [InlineData("matroska,webm", "", ".mkv")]
    [InlineData("webm", "", ".webm")]
    [InlineData("mpegts", "", ".ts")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "mp42", ".mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "isom", ".mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "", ".mp4")]
    [InlineData("mov,mp4,m4a,3gp,3g2,mj2", "qt  ", null)]
    [InlineData("mov", "", null)]
    [InlineData("rm", "", null)]
    public void GetDirectContainerExtension_PreservesCommonFormatsAndRemuxesLegacyFormats(
        string formatName,
        string majorBrand,
        string? expected)
    {
        var container = new PassiveVodBackfillService.ContainerInfo(formatName, majorBrand);

        Assert.Equal(expected, PassiveVodBackfillService.GetDirectContainerExtension(container));
    }

    [Fact]
    public void GetDirectContainerExtension_UnknownContainerRequiresRemux()
    {
        Assert.Null(PassiveVodBackfillService.GetDirectContainerExtension(null));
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
