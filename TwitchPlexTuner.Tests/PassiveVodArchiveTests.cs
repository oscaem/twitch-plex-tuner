using TwitchPlexTuner.Services;

namespace TwitchPlexTuner.Tests;

public class PassiveVodArchiveTests
{
    [Fact]
    public void ArchivedVodId_RemainsRecordedAfterVideoFileIsDeleted()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var archivePath = PassiveVodArchive.GetPath(directory);
            var videoPath = Path.Combine(directory, "video.ts");
            File.WriteAllText(videoPath, "recording");
            PassiveVodArchive.AppendId(archivePath, "vod-123");

            File.Delete(videoPath);

            Assert.Contains("vod-123", PassiveVodArchive.ReadIds(archivePath));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RemoveId_UpdatesArchiveWithoutRemovingOtherIds()
    {
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var archivePath = PassiveVodArchive.GetPath(directory);
            PassiveVodArchive.WriteIds(archivePath, ["vod-123", "vod-456"]);

            Assert.True(PassiveVodArchive.RemoveId(archivePath, "vod-123"));
            Assert.False(PassiveVodArchive.RemoveId(archivePath, "missing"));
            var remainingIds = PassiveVodArchive.ReadIds(archivePath);
            Assert.Single(remainingIds);
            Assert.Contains("vod-456", remainingIds);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
