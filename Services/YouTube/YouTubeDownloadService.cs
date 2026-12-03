using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using YoutubeExplode;
using YoutubeExplode.Common;
using YoutubeExplode.Exceptions;
using YoutubeExplode.Playlists;
using YoutubeExplode.Videos;
using YoutubeExplode.Videos.Streams;

namespace MusicPlayer.Services.YouTube;

/// <summary>
/// Downloads YouTube audio with a small, fixed number of parallel downloads and no artificial pauses.
///
/// This mirrors Tyrrrz's YoutubeDownloader (same author as YoutubeExplode): it queues everything and lets a
/// semaphore admit at most two downloads at a time (its default "parallel limit"), with no sleeps between them.
/// What actually keeps YouTube happy is the low concurrency (looks like a person with two tabs, not a scraper)
/// plus YoutubeExplode's own segmented, rate-friendly stream reads - not a fixed 10s pause. When YouTube does
/// push back (403/429/5xx), we back off with exponential delays on that song only, instead of slowing every song.
/// </summary>
public class YouTubeDownloadService
{
    /// <summary>Same default as YoutubeDownloader's ParallelLimit.</summary>
    public const int DefaultParallelism = 2;

    private const int MaxAttempts = 3;
    private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromSeconds(2);

    private static readonly string[] KnownAudioExtensions = { "webm", "m4a", "mp3", "opus", "ogg" };

    // One client for the whole app: it wraps a single HttpClient (connection reuse, consistent session),
    // which is also what YoutubeDownloader does. It is safe to use from parallel downloads.
    private readonly YoutubeClient _youtube = new();
    private readonly int _parallelism;

    public event EventHandler<DownloadProgressEventArgs>? ProgressChanged;
    public event EventHandler<DownloadCompletedEventArgs>? DownloadCompleted;
    public event EventHandler<DownloadErrorEventArgs>? DownloadError;

    public YouTubeDownloadService(int parallelism = DefaultParallelism)
    {
        _parallelism = Math.Clamp(parallelism, 1, 4);
    }

    /// <summary>Downloads a whole playlist into its own subfolder of <paramref name="baseOutputDirectory"/>.</summary>
    /// <returns>Where the songs went, or null when nothing could be started (bad URL, empty playlist...)</returns>
    public async Task<DownloadResult?> DownloadPlaylistAsync(string playlistUrl, string baseOutputDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            var playlistId = PlaylistId.TryParse(playlistUrl);
            if (playlistId == null)
            {
                OnDownloadError(new DownloadErrorEventArgs("Invalid playlist URL. Please provide a valid YouTube playlist URL.", null));
                return null;
            }

            OnProgressChanged(new DownloadProgressEventArgs("Fetching playlist information...", 0, 0, null));
            var playlist = await _youtube.Playlists.GetAsync(playlistId.Value, cancellationToken);
            var videos = await _youtube.Playlists.GetVideosAsync(playlistId.Value, cancellationToken).CollectAsync();

            if (videos.Count == 0)
            {
                OnDownloadError(new DownloadErrorEventArgs("Playlist is empty or not accessible", null));
                return null;
            }

            var outputDirectory = Path.Combine(baseOutputDirectory, SanitizeFileName(playlist.Title));
            Directory.CreateDirectory(outputDirectory);

            OnProgressChanged(new DownloadProgressEventArgs($"Found {videos.Count} songs in playlist: {playlist.Title}", 0, videos.Count, null));

            var jobs = videos
                .Select(v => new DownloadJob(v.Title, _ => Task.FromResult<IVideo>(v)))
                .ToList();

            return await RunQueueAsync(jobs, outputDirectory, isPlaylist: true, playlist.Title, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            OnDownloadError(new DownloadErrorEventArgs($"Playlist download failed: {ex.Message}", null));
            return null;
        }
    }

    /// <summary>Downloads one or more single videos (newline/comma separated) straight into <paramref name="outputDirectory"/>.</summary>
    public async Task<DownloadResult?> DownloadVideosAsync(string videoUrls, string outputDirectory, CancellationToken cancellationToken = default)
    {
        try
        {
            var urls = videoUrls
                .Split(new[] { '\n', '\r', ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (urls.Count == 0)
            {
                OnDownloadError(new DownloadErrorEventArgs("No valid video URLs provided.", null));
                return null;
            }

            Directory.CreateDirectory(outputDirectory);
            OnProgressChanged(new DownloadProgressEventArgs($"Found {urls.Count} video URL(s) to download", 0, urls.Count, null));

            var jobs = new List<DownloadJob>();
            foreach (var url in urls)
            {
                var videoId = VideoId.TryParse(url);
                if (videoId == null)
                {
                    OnDownloadError(new DownloadErrorEventArgs($"Invalid video URL: {url}", null));
                    continue;
                }

                // Metadata is fetched inside the queue, so it is covered by the same concurrency limit and retries
                var id = videoId.Value;
                jobs.Add(new DownloadJob(url, async ct => await _youtube.Videos.GetAsync(id, ct)));
            }

            if (jobs.Count == 0) return null;

            return await RunQueueAsync(jobs, outputDirectory, isPlaylist: false, null, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            OnDownloadError(new DownloadErrorEventArgs($"Video download failed: {ex.Message}", null));
            return null;
        }
    }

    private async Task<DownloadResult> RunQueueAsync(
        IReadOnlyList<DownloadJob> jobs,
        string outputDirectory,
        bool isPlaylist,
        string? playlistTitle,
        CancellationToken cancellationToken)
    {
        var total = jobs.Count;
        var finished = 0;
        var saved = new ConcurrentBag<string>();
        var failed = 0;
        var skipped = 0;

        // Two songs in one batch can share a title; reserve file names so parallel downloads never write the same file
        var reservedNames = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);

        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = _parallelism,
            CancellationToken = cancellationToken
        };

        try
        {
            await Parallel.ForEachAsync(jobs, options, async (job, ct) =>
            {
                string title = job.Label;
                try
                {
                    var video = await WithRetriesAsync(job.ResolveAsync, title, ct);
                    title = video.Title;

                    var baseName = SanitizeFileName(video.Title);
                    var existing = FindExistingDownload(outputDirectory, baseName);
                    if (existing != null)
                    {
                        // Re-running a playlist only fetches what is missing, so an interrupted download can just be restarted
                        Interlocked.Increment(ref skipped);
                        saved.Add(existing);
                        var doneSkip = Interlocked.Increment(ref finished);
                        OnProgressChanged(new DownloadProgressEventArgs($"Already downloaded, skipped: {title}", doneSkip, total, null));
                        return;
                    }

                    if (!reservedNames.TryAdd(baseName, 0))
                    {
                        baseName = $"{baseName} [{video.Id}]";
                        reservedNames.TryAdd(baseName, 0);
                    }

                    OnProgressChanged(new DownloadProgressEventArgs($"Downloading: {title}", Volatile.Read(ref finished), total, title));

                    var filePath = await WithRetriesAsync(
                        innerCt => DownloadAudioAsync(video, outputDirectory, baseName, innerCt),
                        title,
                        ct);

                    if (!await CoverArtEmbedder.TryEmbedAsync(video, filePath, ct))
                    {
                        OnProgressChanged(new DownloadProgressEventArgs(
                            $"Could not add cover art for '{title}' - the song was saved without it",
                            Volatile.Read(ref finished), total, null));
                    }

                    saved.Add(filePath);
                    var done = Interlocked.Increment(ref finished);
                    OnDownloadCompleted(new DownloadCompletedEventArgs(title, done, total));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // One bad video (private, region-locked, removed...) never stops the rest of the queue
                    Interlocked.Increment(ref failed);
                    Interlocked.Increment(ref finished);
                    OnDownloadError(new DownloadErrorEventArgs(DescribeFailure(ex), title));
                }
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            OnProgressChanged(new DownloadProgressEventArgs(
                $"Download cancelled. {saved.Count} of {total} song(s) are saved.",
                Volatile.Read(ref finished), total, null, outputDirectory));

            return new DownloadResult(outputDirectory, isPlaylist, playlistTitle, saved.ToList(), failed, skipped, Cancelled: true);
        }

        var summary = $"Done! {saved.Count - skipped} downloaded"
                      + (skipped > 0 ? $", {skipped} already there" : "")
                      + (failed > 0 ? $", {failed} failed" : "")
                      + ".";
        OnProgressChanged(new DownloadProgressEventArgs(summary, total, total, null, outputDirectory));

        return new DownloadResult(outputDirectory, isPlaylist, playlistTitle, saved.ToList(), failed, skipped, Cancelled: false);
    }

    /// <summary>
    /// Runs <paramref name="action"/> and retries it on errors that are likely to go away (403/429/5xx, dropped
    /// connections, timeouts) with exponential backoff plus jitter: ~2s, ~4s. Errors that will never succeed
    /// (private or removed video, no audio stream) fail immediately.
    /// </summary>
    private async Task<T> WithRetriesAsync<T>(Func<CancellationToken, Task<T>> action, string title, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await action(ct);
            }
            catch (Exception ex) when (attempt < MaxAttempts && IsTransient(ex, ct))
            {
                var delay = BaseRetryDelay * Math.Pow(2, attempt - 1)
                            + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));

                // Being told to slow down deserves a longer break than a one-off hiccup
                if (IsStatus(ex, HttpStatusCode.TooManyRequests))
                    delay += TimeSpan.FromSeconds(10);

                OnProgressChanged(new DownloadProgressEventArgs(
                    $"Retrying '{title}' in {delay.TotalSeconds:0}s ({ex.Message})", -1, -1, null));

                await Task.Delay(delay, ct);
            }
        }
    }

    private static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        // Private/removed/age-gated videos and similar will never work, no matter how often we ask
        VideoUnavailableException or VideoUnplayableException or PlaylistUnavailableException => false,
        NoAudioStreamException => false,
        OperationCanceledException when ct.IsCancellationRequested => false,
        // HttpClient timeout surfaces as TaskCanceledException without our token being cancelled
        OperationCanceledException => true,
        HttpRequestException http => http.StatusCode is null
                                     or HttpStatusCode.Forbidden
                                     or HttpStatusCode.TooManyRequests
                                     or >= HttpStatusCode.InternalServerError,
        IOException => true,
        YoutubeExplodeException => true,
        _ => false
    };

    private static bool IsStatus(Exception ex, HttpStatusCode code) =>
        ex is HttpRequestException http
        && (http.StatusCode == code || http.Message.Contains(((int)code).ToString(), StringComparison.Ordinal));

    private static string DescribeFailure(Exception ex) => ex switch
    {
        _ when IsStatus(ex, HttpStatusCode.Forbidden) =>
            "YouTube refused to serve the audio stream (HTTP 403) even after retrying. YouTube changes its " +
            "download protection regularly; updating to a build with a newer YoutubeExplode usually fixes it.",
        _ when IsStatus(ex, HttpStatusCode.TooManyRequests) =>
            "YouTube is rate limiting this connection (HTTP 429). Wait a bit and run the download again; " +
            "songs that are already saved will be skipped.",
        _ => ex.Message
    };

    /// <returns>Path of the saved audio file</returns>
    private async Task<string> DownloadAudioAsync(IVideo video, string outputDirectory, string baseName, CancellationToken ct)
    {
        // Stream URLs are short-lived and signed, so every attempt asks YouTube for a fresh manifest
        var manifest = await _youtube.Videos.Streams.GetManifestAsync(video.Id, ct);
        var candidates = PickAudioStreams(manifest);

        if (candidates.Count == 0)
            throw new NoAudioStreamException();

        HttpRequestException? lastForbidden = null;

        foreach (var streamInfo in candidates)
        {
            var filePath = Path.Combine(outputDirectory, $"{baseName}.{FileExtensionFor(streamInfo.Container)}");
            // Write to a temp name and rename at the end: a crash or cancel never leaves a half file that
            // looks finished (which the "skip already downloaded" check would then trust)
            var partPath = filePath + ".part";

            try
            {
                await _youtube.Videos.Streams.DownloadAsync(streamInfo, partPath, cancellationToken: ct);
                File.Move(partPath, filePath, overwrite: true);
                return filePath;
            }
            catch (HttpRequestException ex) when (IsStatus(ex, HttpStatusCode.Forbidden))
            {
                // YouTube refused this particular stream URL - try the next container before retrying everything
                lastForbidden = ex;
                TryDeleteFile(partPath);
            }
            catch
            {
                TryDeleteFile(partPath);
                throw;
            }
        }

        // Every container was refused: let the retry loop fetch a fresh manifest and try again
        throw lastForbidden!;
    }

    /// <summary>
    /// Best audio-only stream per container, WebM (Opus) first because that is what the player prefers,
    /// then MP4 (AAC) as a fallback in case YouTube refuses the WebM one.
    /// </summary>
    private static List<IStreamInfo> PickAudioStreams(StreamManifest manifest)
    {
        var audioStreams = manifest.GetAudioOnlyStreams().ToList();
        var candidates = new List<IStreamInfo>();

        var webm = audioStreams.Where(s => s.Container == Container.WebM).TryGetWithHighestBitrate();
        if (webm != null) candidates.Add(webm);

        var mp4 = audioStreams.Where(s => s.Container == Container.Mp4).TryGetWithHighestBitrate();
        if (mp4 != null) candidates.Add(mp4);

        var other = audioStreams
            .Where(s => s.Container != Container.WebM && s.Container != Container.Mp4)
            .TryGetWithHighestBitrate();
        if (other != null) candidates.Add(other);

        return candidates;
    }

    private static string? FindExistingDownload(string directory, string baseName) =>
        KnownAudioExtensions
            .Select(ext => Path.Combine(directory, $"{baseName}.{ext}"))
            .FirstOrDefault(File.Exists);

    // Audio-only MP4 is conventionally .m4a, which is also what the library scanner looks for
    private static string FileExtensionFor(Container container) =>
        container == Container.Mp4 ? "m4a" : container.Name;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // A leftover partial file is not worth failing the download over
        }
    }

    private static string SanitizeFileName(string fileName)
    {
        var invalidChars = Path.GetInvalidFileNameChars();
        var sanitized = string.Join("_", fileName.Split(invalidChars, StringSplitOptions.RemoveEmptyEntries));

        // Limit length to avoid filesystem issues
        if (sanitized.Length > 200)
            sanitized = sanitized.Substring(0, 200);

        sanitized = sanitized.Trim().TrimEnd('.');
        return string.IsNullOrEmpty(sanitized) ? "Untitled" : sanitized;
    }

    protected virtual void OnProgressChanged(DownloadProgressEventArgs e) => ProgressChanged?.Invoke(this, e);

    protected virtual void OnDownloadCompleted(DownloadCompletedEventArgs e) => DownloadCompleted?.Invoke(this, e);

    protected virtual void OnDownloadError(DownloadErrorEventArgs e) => DownloadError?.Invoke(this, e);

    private sealed record DownloadJob(string Label, Func<CancellationToken, Task<IVideo>> ResolveAsync);

    private sealed class NoAudioStreamException()
        : InvalidOperationException("No audio-only stream was offered for this video");
}

/// <summary>What a finished (or cancelled) batch produced, so the caller can add it to the library.</summary>
public sealed record DownloadResult(
    string OutputDirectory,
    bool IsPlaylist,
    string? PlaylistTitle,
    IReadOnlyList<string> SavedFiles,
    int FailedCount,
    int SkippedCount,
    bool Cancelled);

public class DownloadProgressEventArgs : EventArgs
{
    public string Message { get; }

    /// <summary>Songs finished so far, or -1 when this message does not change the count (e.g. a retry notice).</summary>
    public int CurrentIndex { get; }

    /// <summary>Songs in the batch, or -1 when this message does not change it.</summary>
    public int TotalCount { get; }

    public string? CurrentVideoTitle { get; }
    public string? OutputPath { get; }

    public DownloadProgressEventArgs(string message, int currentIndex, int totalCount, string? currentVideoTitle, string? outputPath = null)
    {
        Message = message;
        CurrentIndex = currentIndex;
        TotalCount = totalCount;
        CurrentVideoTitle = currentVideoTitle;
        OutputPath = outputPath;
    }
}

public class DownloadCompletedEventArgs : EventArgs
{
    public string VideoTitle { get; }
    public int CompletedCount { get; }
    public int TotalCount { get; }

    public DownloadCompletedEventArgs(string videoTitle, int completedCount, int totalCount)
    {
        VideoTitle = videoTitle;
        CompletedCount = completedCount;
        TotalCount = totalCount;
    }
}

public class DownloadErrorEventArgs : EventArgs
{
    public string ErrorMessage { get; }
    public string? VideoTitle { get; }

    public DownloadErrorEventArgs(string errorMessage, string? videoTitle)
    {
        ErrorMessage = errorMessage;
        VideoTitle = videoTitle;
    }
}
