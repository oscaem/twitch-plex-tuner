using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TwitchPlexTuner.Models;

namespace TwitchPlexTuner.Services;

public sealed class PassiveVodBackfillService : BackgroundService
{
    private static readonly string[] PreferredCodecs = ["av1", "h264"];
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
    private readonly TimeSpan _syncInterval;
    private readonly bool _repairExisting;
    private readonly int _segmentThreads;
    private readonly Dictionary<string, DateTime> _retryAfter = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _startAfterVideoByEntry = new(StringComparer.Ordinal);
    private readonly HashSet<string> _repairedEntries = new(StringComparer.Ordinal);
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
        _repairExisting = ParseBooleanSetting("PASSIVE_REPAIR_EXISTING", false);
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
                "Passive VOD backfill started. Output: {Path}; poll interval: {Hours} hours; repair existing: {Repair}; segment threads: {Threads}.",
                _recordingPath, _syncInterval.TotalHours, _repairExisting, _segmentThreads);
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

        var videosByEntry = new Dictionary<string, List<TwitchVideo>>(StringComparer.Ordinal);
        if (_repairExisting)
        {
            foreach (var entry in entries)
            {
                var entryKey = GetEntryKey(entry);
                if (_repairedEntries.Contains(entryKey))
                    continue;

                try
                {
                    var videos = await _twitchService.GetAvailableVideosAsync(entry.Login, ct);
                    await RepairExistingFilesAsync(entry, videos, ct);
                    _repairedEntries.Add(entryKey);
                    videosByEntry[entryKey] = videos;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (PriorityLiveRecordingException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Could not complete existing VOD repair for {Name}; new VOD downloads remain paused until this check succeeds.",
                        entry.Name);
                }
            }

            if (entries.Any(entry => !_repairedEntries.Contains(GetEntryKey(entry))))
                return;
        }

        var startIndex = _nextEntryIndex % entries.Count;
        _nextEntryIndex = (startIndex + 1) % entries.Count;
        for (var offset = 0; offset < entries.Count; offset++)
        {
            if (_recordingService.HasActiveLiveRecording)
                return;

            var entry = entries[(startIndex + offset) % entries.Count];
            var entryKey = GetEntryKey(entry);
            List<TwitchVideo> videos;
            try
            {
                if (videosByEntry.TryGetValue(entryKey, out var cachedVideos))
                    videos = cachedVideos;
                else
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

                var outputPath = GetOutputPath(entry, video);
                if (File.Exists(outputPath))
                {
                    var existingMedia = await ProbeMediaAsync(outputPath, ct);
                    if (IsDesiredMedia(existingMedia, outputPath))
                    {
                        try
                        {
                            PassiveVodArchive.AppendId(archivePath, video.Id);
                            _logger.LogInformation("Archived existing valid VOD {VideoId} for {Name}: {Path}",
                                video.Id, entry.Name, outputPath);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "Unable to archive existing VOD {VideoId} for {Name}.", video.Id, entry.Name);
                        }
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Existing VOD file for {Name}/{VideoId} is not a verified 720p AV1/H.264 MKV. It is being left untouched; enable PASSIVE_REPAIR_EXISTING to replace it.",
                            entry.Name, video.Id);
                    }
                    continue;
                }

                var result = await DownloadAndFinalizeAsync(entry, video, outputPath, ct);
                if (result == DownloadResult.Completed)
                {
                    try
                    {
                        PassiveVodArchive.AppendId(archivePath, video.Id);
                        archivedIds.Add(video.Id);
                        _logger.LogInformation("Completed and archived 720p VOD {VideoId} for {Name}: {Path}",
                            video.Id, entry.Name, outputPath);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "VOD {VideoId} was finalized but could not be added to the archive.", video.Id);
                    }
                    return;
                }

                if (result == DownloadResult.Failed)
                {
                    _retryAfter[retryKey] = DateTime.UtcNow.Add(RetryDelay);
                    _startAfterVideoByEntry[entryKey] = video.Id;
                }
                return;
            }
        }
    }

    private async Task RepairExistingFilesAsync(
        PassiveRecordEntry entry,
        IReadOnlyCollection<TwitchVideo> availableVideos,
        CancellationToken ct)
    {
        var streamerDirectory = GetStreamerDirectory(entry);
        Directory.CreateDirectory(streamerDirectory);
        var archivePath = PassiveVodArchive.GetPath(streamerDirectory);
        var archivedIds = PassiveVodArchive.ReadIds(archivePath);
        var availableIds = availableVideos.Select(video => video.Id).ToHashSet(StringComparer.Ordinal);
        var filesById = Directory.EnumerateFiles(streamerDirectory)
            .Select(path => (Path: path, Id: GetVideoIdFromFilename(path)))
            .Where(item => item.Id != null && availableIds.Contains(item.Id))
            .GroupBy(item => item.Id!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Select(item => item.Path).ToList(), StringComparer.Ordinal);

        foreach (var video in availableVideos)
        {
            ct.ThrowIfCancellationRequested();
            filesById.TryGetValue(video.Id, out var files);
            files ??= new List<string>();
            var validFiles = new List<string>();
            foreach (var file in files)
            {
                var media = await ProbeMediaAsync(file, ct);
                if (HasDesiredMediaProperties(media))
                    validFiles.Add(file);
            }

            var outputPath = GetOutputPath(entry, video);
            if (validFiles.Count > 0)
            {
                var selectedFile = validFiles.FirstOrDefault(file =>
                    PathsMatch(file, outputPath))
                    ?? validFiles[0];
                if (!PathsMatch(selectedFile, outputPath))
                {
                    if (File.Exists(outputPath))
                        File.Delete(outputPath);
                    File.Move(selectedFile, outputPath);
                    _logger.LogInformation("Renamed verified existing VOD {VideoId} to the canonical filename: {Path}",
                        video.Id, outputPath);
                }

                foreach (var file in files.Where(file =>
                    !PathsMatch(file, outputPath)))
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }

                if (archivedIds.Add(video.Id))
                    _logger.LogInformation("Added verified existing VOD {VideoId} to the archive for {Name}.", video.Id, entry.Name);
            }
            else
            {
                foreach (var file in files)
                {
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                        _logger.LogInformation(
                            "Removed available but unsuitable VOD file {Path}; it will be downloaded again in the verified format.",
                            file);
                    }
                }

                if (archivedIds.Remove(video.Id))
                    _logger.LogInformation("Removed VOD {VideoId} from the archive so it can be downloaded again.", video.Id);
            }
        }

        if (availableVideos.Count > 0 || File.Exists(archivePath))
            PassiveVodArchive.WriteIds(archivePath, archivedIds);
    }

    private async Task<DownloadResult> DownloadAndFinalizeAsync(
        PassiveRecordEntry entry,
        TwitchVideo video,
        string outputPath,
        CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(outputPath)!;
        Directory.CreateDirectory(directory);

        foreach (var codec in PreferredCodecs)
        {
            if (_recordingService.HasActiveLiveRecording)
                return DownloadResult.AbortedForLiveRecording;

            var downloadPath = outputPath + $".{codec}.download";
            var remuxPath = outputPath + ".partial.mkv";
            DeleteIfExists(downloadPath);
            DeleteIfExists(remuxPath);

            try
            {
                var streamlinkPsi = CreateProcess("streamlink");
                StreamlinkArguments.AddTwitchOAuthHeader(streamlinkPsi, _twitchOAuthToken);
                streamlinkPsi.ArgumentList.Add("--twitch-supported-codecs=" + codec);
                streamlinkPsi.ArgumentList.Add("--stream-segment-threads");
                streamlinkPsi.ArgumentList.Add(_segmentThreads.ToString());
                streamlinkPsi.ArgumentList.Add("--output");
                streamlinkPsi.ArgumentList.Add(downloadPath);
                streamlinkPsi.ArgumentList.Add(video.Url);
                streamlinkPsi.ArgumentList.Add("720p");

                _logger.LogInformation(
                    "Downloading passive VOD {VideoId} for {Name} at 720p, preferring {Codec}.",
                    video.Id, entry.Name, codec);
                var downloadResult = await RunProcessAsync(streamlinkPsi, ct);
                if (downloadResult == null)
                {
                    DeleteIfExists(downloadPath);
                    return DownloadResult.AbortedForLiveRecording;
                }
                if (downloadResult.ExitCode != 0 || !File.Exists(downloadPath))
                {
                    _logger.LogWarning(
                        "Streamlink {Codec} attempt failed for VOD {VideoId} (exit code {ExitCode}): {Error}",
                        codec, video.Id, downloadResult.ExitCode, TrimLog(downloadResult.StandardError));
                    DeleteIfExists(downloadPath);
                    continue;
                }

                if (_recordingService.HasActiveLiveRecording)
                {
                    DeleteIfExists(downloadPath);
                    return DownloadResult.AbortedForLiveRecording;
                }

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
                    return DownloadResult.AbortedForLiveRecording;
                }
                if (remuxResult.ExitCode != 0 || !File.Exists(remuxPath))
                {
                    _logger.LogWarning("FFmpeg MKV remux failed for VOD {VideoId}: {Error}",
                        video.Id, TrimLog(remuxResult.StandardError));
                    DeleteIfExists(downloadPath);
                    DeleteIfExists(remuxPath);
                    continue;
                }

                var media = await ProbeMediaAsync(remuxPath, ct);
                if (!IsDesiredMedia(media, remuxPath))
                {
                    _logger.LogWarning(
                        "VOD {VideoId} did not verify as a 720p AV1/H.264 Matroska file after the {Codec} attempt.",
                        video.Id, codec);
                    DeleteIfExists(downloadPath);
                    DeleteIfExists(remuxPath);
                    continue;
                }

                if (_recordingService.HasActiveLiveRecording)
                {
                    DeleteIfExists(downloadPath);
                    DeleteIfExists(remuxPath);
                    return DownloadResult.AbortedForLiveRecording;
                }

                File.Move(remuxPath, outputPath, overwrite: true);
                DeleteIfExists(downloadPath);
                return DownloadResult.Completed;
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
                return DownloadResult.AbortedForLiveRecording;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to download or finalize VOD {VideoId} using {Codec}.", video.Id, codec);
                DeleteIfExists(downloadPath);
                DeleteIfExists(remuxPath);
            }
        }

        return DownloadResult.Failed;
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

    private async Task<MediaInfo?> ProbeMediaAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
            return null;

        var psi = CreateProcess("ffprobe");
        AddArguments(psi, "-v", "error", "-show_format", "-show_streams", "-of", "json", path);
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
            var formatName = root.GetProperty("format").GetProperty("format_name").GetString() ?? string.Empty;
            var video = root.GetProperty("streams").EnumerateArray()
                .FirstOrDefault(stream =>
                    stream.TryGetProperty("codec_type", out var codecType) &&
                    codecType.GetString() == "video");
            if (video.ValueKind == JsonValueKind.Undefined ||
                !video.TryGetProperty("codec_name", out var codecNameElement) ||
                !video.TryGetProperty("height", out var heightElement))
                return null;

            return new MediaInfo(formatName, codecNameElement.GetString() ?? string.Empty, heightElement.GetInt32());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            _logger.LogWarning(ex, "ffprobe returned an invalid media description for {Path}.", path);
            return null;
        }
    }

    internal static bool IsDesiredMedia(MediaInfo? media, string path) =>
        Path.GetExtension(path).Equals(".mkv", StringComparison.OrdinalIgnoreCase) &&
        HasDesiredMediaProperties(media);

    internal static bool HasDesiredMediaProperties(MediaInfo? media) =>
        media != null &&
        media.FormatName.Split(',').Contains("matroska", StringComparer.OrdinalIgnoreCase) &&
        media.Height == 720 &&
        PreferredCodecs.Contains(media.VideoCodec, StringComparer.OrdinalIgnoreCase);

    private string GetOutputPath(PassiveRecordEntry entry, TwitchVideo video)
    {
        var streamerDirectory = GetStreamerDirectory(entry);
        var channelName = SanitizeFilename(entry.Name, 60);
        var title = SanitizeFilename(video.Title, 100);
        var videoId = SanitizeFilename(video.Id, 32);
        var timestamp = video.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd_HH-mm");
        return Path.Combine(streamerDirectory, $"{channelName} - {timestamp} - {title} [{videoId}].mkv");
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
        var name = Path.GetFileNameWithoutExtension(path);
        var openBracket = name.LastIndexOf('[');
        if (openBracket < 0 || !name.EndsWith(']'))
            return null;

        var id = name[(openBracket + 1)..^1];
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    private static bool PathsMatch(string first, string second) =>
        Path.GetFullPath(first).Equals(Path.GetFullPath(second), StringComparison.OrdinalIgnoreCase);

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

    private static string TrimLog(string value) =>
        value.Length <= 1000 ? value : value[..1000];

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

    private bool ParseBooleanSetting(string settingName, bool defaultValue)
    {
        var value = Environment.GetEnvironmentVariable(settingName);
        if (string.IsNullOrWhiteSpace(value))
            return defaultValue;

        if (bool.TryParse(value, out var parsed))
            return parsed;

        _logger.LogWarning("Invalid {Setting} value '{Value}'. Using {Default}.", settingName, value, defaultValue);
        return defaultValue;
    }

    private enum DownloadResult
    {
        Completed,
        Failed,
        AbortedForLiveRecording
    }

    internal sealed record MediaInfo(string FormatName, string VideoCodec, int Height);
    private sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);
    private sealed class PriorityLiveRecordingException : Exception
    {
    }
}
