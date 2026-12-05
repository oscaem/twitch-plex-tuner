using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TwitchPlexTuner.Models;

namespace TwitchPlexTuner.Services;

public sealed class PassiveVodBackfillService : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProcessCheckInterval = TimeSpan.FromMilliseconds(500);
    private const int DefaultSegmentThreads = 1;
    private const int MaxSegmentThreads = 32;
    private const int DefaultBackfillIntervalHours = 6;

    private readonly TwitchService _twitchService;
    private readonly RecordingService _recordingService;
    private readonly ILogger<PassiveVodBackfillService> _logger;
    private readonly string _recordingPath;
    private readonly string _twitchOAuthToken;
    private readonly string _streamQuality;
    private readonly TimeSpan _syncInterval;
    private readonly int _segmentThreads;
    private readonly Dictionary<string, DateTime> _retryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _startAfterVideoByEntry = new(StringComparer.Ordinal);
    private int _nextEntryIndex;

    public PassiveVodBackfillService(
        TwitchService twitchService,
        RecordingService recordingService,
        ILogger<PassiveVodBackfillService> logger,
        IOptions<TwitchConfig> config)
    {
        _twitchService = twitchService;
        _recordingService = recordingService;
        _logger = logger;
        _recordingPath = ResolveRecordingPath();
        _twitchOAuthToken = config.Value.TwitchOAuthToken;
        _streamQuality = Environment.GetEnvironmentVariable("STREAM_QUALITY")
            ?? "1080p60,1080p,720p60,720p,best";
        _segmentThreads = GetSegmentThreads();
        _syncInterval = GetBackfillInterval();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (string.IsNullOrEmpty(_recordingPath))
        {
            _logger.LogWarning("Passive VOD backfill is disabled because RECORDING_PATH is not configured.");
            return;
        }

        try
        {
            Directory.CreateDirectory(_recordingPath);
            _logger.LogInformation(
                "Passive VOD backfill started. Output: {Path}; poll interval: {Hours} hours; segment threads: {Threads}.",
                _recordingPath, _syncInterval.TotalHours, _segmentThreads);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to create passive VOD output directory {Path}; backfill is disabled.", _recordingPath);
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SyncAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (PriorityLiveRecordingException)
            {
                _logger.LogInformation("Stopped passive VOD work because a priority live recording started.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in passive VOD backfill loop.");
            }

            try
            {
                await Task.Delay(_syncInterval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task SyncAsync(CancellationToken ct)
    {
        var entries = _twitchService.GetPassiveRecordEntries();
        if (entries.Count == 0)
            return;

        if (_recordingService.HasActiveLiveRecording)
        {
            _logger.LogDebug("Passive VOD backfill is waiting because a priority live recording is active.");
            return;
        }

        var startIndex = _nextEntryIndex % entries.Count;
        _nextEntryIndex = (startIndex + 1) % entries.Count;
        for (var offset = 0; offset < entries.Count; offset++)
        {
            if (_recordingService.HasActiveLiveRecording)
                return;

            var entry = entries[(startIndex + offset) % entries.Count];
            List<TwitchVideo> videos;
            try
            {
                videos = await _twitchService.GetAvailableVideosAsync(entry.Login, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to check available Twitch VODs for {Name}.", entry.Name);
                continue;
            }

            HashSet<string> archivedIds;
            string streamerDirectory;
            string archivePath;
            try
            {
                streamerDirectory = GetStreamerDirectory(entry);
                Directory.CreateDirectory(streamerDirectory);
                archivePath = PassiveVodArchive.GetPath(streamerDirectory);
                archivedIds = PassiveVodArchive.ReadIds(archivePath);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unable to read the VOD archive for {Name}; skipping this entry.", entry.Name);
                continue;
            }

            var orderedVideos = videos.OrderByDescending(video => video.CreatedAt).ToList();
            var videoStartIndex = 0;
            var entryKey = GetEntryKey(entry);
            if (_startAfterVideoByEntry.TryGetValue(entryKey, out var previousVideoId))
            {
                var previousIndex = orderedVideos.FindIndex(video => video.Id == previousVideoId);
                if (previousIndex >= 0)
                    videoStartIndex = (previousIndex + 1) % orderedVideos.Count;
            }

            for (var videoOffset = 0; videoOffset < orderedVideos.Count; videoOffset++)
            {
                var video = orderedVideos[(videoStartIndex + videoOffset) % orderedVideos.Count];
                ct.ThrowIfCancellationRequested();
                if (_recordingService.HasActiveLiveRecording)
                    return;

                var retryKey = $"{entry.Login}/{video.Id}";
                if (_retryAfter.TryGetValue(retryKey, out var retryAt))
                {
                    if (retryAt > DateTime.UtcNow)
                        continue;
                    _retryAfter.Remove(retryKey);
                }

                if (archivedIds.Contains(video.Id))
                    continue;

                var existingFiles = FindFilesForVideo(streamerDirectory, video.Id);
                if (existingFiles.Count > 0)
                {
                    try
                    {
                        PassiveVodArchive.AppendId(archivePath, video.Id);
                        archivedIds.Add(video.Id);
                        _logger.LogInformation(
                            "Archived existing passive VOD {VideoId} for {Name} without probing or replacing it: {Path}",
                            video.Id, entry.Name, existingFiles[0]);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unable to archive existing VOD {VideoId} for {Name}; leaving its files untouched.",
                            video.Id, entry.Name);
                    }
                    continue;
                }

                var result = await DownloadAndFinalizeAsync(
                    entry,
                    video,
                    GetOutputBasePath(entry, video),
                    ct);
                if (result.Status == DownloadStatus.Completed)
                {
                    try
                    {
                        PassiveVodArchive.AppendId(archivePath, video.Id);
                        archivedIds.Add(video.Id);
                        _logger.LogInformation("Completed and archived Twitch VOD {VideoId} for {Name}: {Path}",
                            video.Id, entry.Name, result.OutputPath);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "VOD {VideoId} was finalized but could not be added to the archive.", video.Id);
                    }
                    return;
                }

                if (result.Status == DownloadStatus.Failed)
                {
                    _retryAfter[retryKey] = DateTime.UtcNow.Add(RetryDelay);
                    _startAfterVideoByEntry[entryKey] = video.Id;
                }
                return;
            }
        }
    }

    private async Task<DownloadOutcome> DownloadAndFinalizeAsync(
        PassiveRecordEntry entry,
        TwitchVideo video,
        string outputBasePath,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(outputBasePath)!;
        Directory.CreateDirectory(directory);

        if (_recordingService.HasActiveLiveRecording)
            return DownloadOutcome.Aborted;

        var downloadPath = outputBasePath + ".download";
        var remuxPath = outputBasePath + ".partial.mkv";
        DeleteIfExists(downloadPath);
        DeleteIfExists(remuxPath);

        try
        {
            var streamlinkPsi = CreateProcess("streamlink");
            StreamlinkArguments.AddTwitchOAuthHeader(streamlinkPsi, _twitchOAuthToken);
            streamlinkPsi.ArgumentList.Add("--stream-segment-threads");
            streamlinkPsi.ArgumentList.Add(_segmentThreads.ToString());
            streamlinkPsi.ArgumentList.Add("--output");
            streamlinkPsi.ArgumentList.Add(downloadPath);
            streamlinkPsi.ArgumentList.Add(video.Url);
            streamlinkPsi.ArgumentList.Add(_streamQuality);

            _logger.LogInformation(
                "Downloading passive VOD {VideoId} for {Name} using quality preference {Quality}.",
                video.Id, entry.Name, _streamQuality);
            var downloadResult = await RunProcessAsync(streamlinkPsi, ct);
            if (downloadResult == null)
            {
                DeleteIfExists(downloadPath);
                return DownloadOutcome.Aborted;
            }
            if (downloadResult.ExitCode != 0 || !File.Exists(downloadPath))
            {
                _logger.LogWarning(
                    "Streamlink failed for VOD {VideoId} (exit code {ExitCode}). stdout: {StandardOutput}; stderr: {StandardError}",
                    video.Id,
                    downloadResult.ExitCode,
                    FormatProcessOutput(downloadResult.StandardOutput),
                    FormatProcessOutput(downloadResult.StandardError));
                DeleteIfExists(downloadPath);
                return DownloadOutcome.Failed;
            }

            if (_recordingService.HasActiveLiveRecording)
            {
                DeleteIfExists(downloadPath);
                return DownloadOutcome.Aborted;
            }

            var sourceContainer = await ProbeContainerAsync(downloadPath, ct);
            if (sourceContainer == null)
            {
                DeleteIfExists(downloadPath);
                return DownloadOutcome.Failed;
            }

            var directExtension = GetDirectContainerExtension(sourceContainer);
            var candidatePath = downloadPath;
            var finalPath = directExtension == null ? outputBasePath + ".mkv" : outputBasePath + directExtension;
            if (directExtension == null)
            {
                var remuxPsi = CreateProcess("ffmpeg");
                AddArguments(remuxPsi,
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                    "-i", downloadPath,
                    "-map", "0:v:0", "-map", "0:a?",
                    "-c", "copy", "-f", "matroska", remuxPath);
                var remuxResult = await RunProcessAsync(remuxPsi, ct);
                if (remuxResult == null)
                {
                    DeleteIfExists(downloadPath);
                    DeleteIfExists(remuxPath);
                    return DownloadOutcome.Aborted;
                }
                if (remuxResult.ExitCode != 0 || !File.Exists(remuxPath))
                {
                    _logger.LogWarning("FFmpeg MKV remux failed for VOD {VideoId}: {Error}",
                        video.Id, TrimLog(remuxResult.StandardError));
                    DeleteIfExists(downloadPath);
                    DeleteIfExists(remuxPath);
                    return DownloadOutcome.Failed;
                }

                candidatePath = remuxPath;
            }

            if (_recordingService.HasActiveLiveRecording)
            {
                DeleteIfExists(downloadPath);
                DeleteIfExists(remuxPath);
                return DownloadOutcome.Aborted;
            }

            if (File.Exists(finalPath))
            {
                _logger.LogWarning("Refusing to overwrite an existing passive VOD file: {Path}", finalPath);
                DeleteIfExists(downloadPath);
                DeleteIfExists(remuxPath);
                return DownloadOutcome.Failed;
            }

            File.Move(candidatePath, finalPath);
            DeleteIfExists(downloadPath);
            DeleteIfExists(remuxPath);
            return new DownloadOutcome(DownloadStatus.Completed, finalPath);
        }
        catch (OperationCanceledException)
        {
            DeleteIfExists(downloadPath);
            DeleteIfExists(remuxPath);
            throw;
        }
        catch (PriorityLiveRecordingException)
        {
            DeleteIfExists(downloadPath);
            DeleteIfExists(remuxPath);
            return DownloadOutcome.Aborted;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to download or finalize VOD {VideoId}.", video.Id);
            DeleteIfExists(downloadPath);
            DeleteIfExists(remuxPath);
        }

        return DownloadOutcome.Failed;
    }

    private async Task<ProcessResult?> RunProcessAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = new Process { StartInfo = psi };
        process.Start();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        try
        {
            while (!process.HasExited)
            {
                if (_recordingService.HasActiveLiveRecording)
                {
                    await KillProcessTreeAsync(process);
                    await Task.WhenAll(stdoutTask, stderrTask);
                    _logger.LogInformation("Aborted passive VOD work because a priority live recording started.");
                    return null;
                }

                await Task.Delay(ProcessCheckInterval, ct);
            }

            await process.WaitForExitAsync(ct);
            return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            await KillProcessTreeAsync(process);
            await Task.WhenAll(stdoutTask, stderrTask);
            throw;
        }
        finally
        {
            await KillProcessTreeAsync(process);
        }
    }

    private static async Task KillProcessTreeAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process may exit between checking HasExited and sending the kill signal.
        }

        await process.WaitForExitAsync(CancellationToken.None);
    }

    private async Task<ContainerInfo?> ProbeContainerAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        var psi = CreateProcess("ffprobe");
        AddArguments(psi, "-v", "error", "-show_format", "-of", "json", path);
        var result = await RunProcessAsync(psi, ct);
        if (result == null)
        {
            if (_recordingService.HasActiveLiveRecording)
                throw new PriorityLiveRecordingException();
            return null;
        }
        if (result.ExitCode != 0)
        {
            _logger.LogDebug("ffprobe could not inspect {Path}: {Error}", path, TrimLog(result.StandardError));
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(result.StandardOutput);
            var root = document.RootElement;
            var format = root.GetProperty("format");
            var formatName = format.GetProperty("format_name").GetString() ?? string.Empty;
            var majorBrand = string.Empty;
            if (format.TryGetProperty("tags", out var tags) &&
                tags.TryGetProperty("major_brand", out var majorBrandElement))
                majorBrand = majorBrandElement.GetString() ?? string.Empty;
            return new ContainerInfo(formatName, majorBrand);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _logger.LogWarning(ex, "ffprobe returned an invalid media description for {Path}.", path);
            return null;
        }
    }

    internal static string? GetDirectContainerExtension(ContainerInfo? media)
    {
        if (media == null)
            return null;

        var formats = media.FormatName.Split(',');
        if (formats.Contains("matroska", StringComparer.OrdinalIgnoreCase))
            return ".mkv";
        if (formats.Contains("webm", StringComparer.OrdinalIgnoreCase))
            return ".webm";
        if (formats.Contains("mpegts", StringComparer.OrdinalIgnoreCase))
            return ".ts";
        if (formats.Contains("avi", StringComparer.OrdinalIgnoreCase))
            return ".avi";
        if (formats.Contains("flv", StringComparer.OrdinalIgnoreCase))
            return ".flv";
        if (formats.Contains("mpeg", StringComparer.OrdinalIgnoreCase) ||
            formats.Contains("mpegvideo", StringComparer.OrdinalIgnoreCase))
            return ".mpg";
        if (formats.Contains("asf", StringComparer.OrdinalIgnoreCase))
            return ".asf";
        if (formats.Contains("ogg", StringComparer.OrdinalIgnoreCase))
            return ".ogv";

        if (formats.Contains("mp4", StringComparer.OrdinalIgnoreCase))
        {
            var brand = media.MajorBrand.Trim();
            if (brand.StartsWith("qt", StringComparison.OrdinalIgnoreCase))
                return null;
            return ".mp4";
        }

        if (formats.Contains("mov", StringComparer.OrdinalIgnoreCase))
            return null;

        return null;
    }

    private string GetOutputBasePath(PassiveRecordEntry entry, TwitchVideo video)
    {
        var streamerDirectory = GetStreamerDirectory(entry);
        var channelName = SanitizeFilename(entry.Name, 60);
        var title = SanitizeFilename(video.Title, 100);
        var videoId = SanitizeFilename(video.Id, 32);
        var timestamp = video.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd_HH-mm");
        return Path.Combine(streamerDirectory, $"{channelName} - {timestamp} - {title} [{videoId}]");
    }

    private string GetStreamerDirectory(PassiveRecordEntry entry)
    {
        var streamerName = SanitizeFilename(entry.Name, 100);
        return string.IsNullOrWhiteSpace(entry.Group)
            ? Path.Combine(_recordingPath, streamerName)
            : Path.Combine(_recordingPath, SanitizeFilename(entry.Group, 100), streamerName);
    }

    private static string GetEntryKey(PassiveRecordEntry entry) =>
        Path.GetFullPath(Path.Combine(
            string.IsNullOrWhiteSpace(entry.Group) ? string.Empty : SanitizeFilename(entry.Group, 100),
            SanitizeFilename(entry.Name, 100))) + "|" + entry.Login;

    private static string? GetVideoIdFromFilename(string path)
    {
        if (path.EndsWith(".download", StringComparison.OrdinalIgnoreCase))
            return null;

        var name = Path.GetFileNameWithoutExtension(path);
        var openBracket = name.LastIndexOf('[');
        if (openBracket < 0 || !name.EndsWith(']'))
            return null;

        var id = name[(openBracket + 1)..^1];
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static List<string> FindFilesForVideo(string directory, string videoId) =>
        Directory.EnumerateFiles(directory)
            .Where(path => string.Equals(GetVideoIdFromFilename(path), videoId, StringComparison.Ordinal))
            .ToList();

    internal static string SanitizeFilename(string value, int maxLength)
    {
        var invalidChars = Path.GetInvalidFileNameChars().ToHashSet();
        invalidChars.UnionWith("<>:\"/\\|?*");
        var sanitized = new string(value
            .Select(character => char.IsControl(character) || invalidChars.Contains(character) ? '_' : character)
            .ToArray())
            .Trim()
            .TrimEnd('.');

        if (string.IsNullOrWhiteSpace(sanitized))
            sanitized = "_";
        if (sanitized.Length > maxLength)
            sanitized = sanitized[..maxLength].TrimEnd('.', ' ');

        var baseName = Path.GetFileNameWithoutExtension(sanitized);
        if (new[] { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" }
            .Contains(baseName, StringComparer.OrdinalIgnoreCase))
            sanitized = "_" + sanitized;

        return sanitized;
    }

    private static ProcessStartInfo CreateProcess(string executable)
    {
        return new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
    }

    private static void AddArguments(ProcessStartInfo psi, params string[] arguments)
    {
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
            File.Delete(path);
    }

    private static string FormatProcessOutput(string value)
    {
        const int maxLength = 4000;
        if (string.IsNullOrWhiteSpace(value))
            return "(empty)";

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength
            ? trimmed
            : trimmed[..maxLength] + "… [truncated]";
    }

    private static string TrimLog(string value) =>
        value.Length <= 1000 ? value : value[..1000] + "… [truncated]";

    private string ResolveRecordingPath()
    {
        var envPath = Environment.GetEnvironmentVariable("RECORDING_PATH");
        if (!string.IsNullOrEmpty(envPath))
            return envPath;
        return Directory.Exists("/recordings") ? "/recordings" : string.Empty;
    }

    private int GetSegmentThreads()
    {
        var setting = Environment.GetEnvironmentVariable("PASSIVE_DOWNLOAD_SEGMENT_THREADS");
        if (string.IsNullOrWhiteSpace(setting))
            return DefaultSegmentThreads;

        if (int.TryParse(setting, out var threads) && threads is >= 1 and <= MaxSegmentThreads)
            return threads;

        _logger.LogWarning(
            "Invalid PASSIVE_DOWNLOAD_SEGMENT_THREADS value '{Value}'. Using default {Default} (allowed range: 1-{Maximum}).",
            setting, DefaultSegmentThreads, MaxSegmentThreads);
        return DefaultSegmentThreads;
    }

    private TimeSpan GetBackfillInterval()
    {
        var setting = Environment.GetEnvironmentVariable("PASSIVE_BACKFILL_INTERVAL_HOURS");
        if (string.IsNullOrWhiteSpace(setting))
            return TimeSpan.FromHours(DefaultBackfillIntervalHours);

        var hours = ParseBackfillIntervalHours(setting);
        if (hours.HasValue)
            return TimeSpan.FromHours(hours.Value);

        _logger.LogWarning(
            "Invalid PASSIVE_BACKFILL_INTERVAL_HOURS value '{Value}'. Using default {Default} hours (allowed range: 1 or greater).",
            setting, DefaultBackfillIntervalHours);
        return TimeSpan.FromHours(DefaultBackfillIntervalHours);
    }

    internal static int? ParseBackfillIntervalHours(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return null;

        return int.TryParse(setting, out var hours) && hours >= 1
            ? hours
            : null;
    }

    private enum DownloadStatus
    {
        Completed,
        Failed,
        Aborted
    }

    private sealed record DownloadOutcome(DownloadStatus Status, string OutputPath = "")
    {
        public static DownloadOutcome Failed => new(DownloadStatus.Failed);
        public static DownloadOutcome Aborted => new(DownloadStatus.Aborted);
    }
    internal sealed record ContainerInfo(string FormatName, string MajorBrand = "");
    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
    private sealed class PriorityLiveRecordingException : Exception
    {
    }
}
