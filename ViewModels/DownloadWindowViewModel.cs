using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MusicPlayer.Services;
using MusicPlayer.Services.YouTube;

namespace MusicPlayer.ViewModels;

public partial class DownloadWindowViewModel : ViewModelBase, IDisposable
{
    private readonly YouTubeDownloadService _downloadService;
    private readonly SettingsService _settingsService;
    private readonly Func<DownloadResult, Task>? _importToLibrary;
    private CancellationTokenSource? _cancellationTokenSource;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UrlLabelText))]
    [NotifyPropertyChangedFor(nameof(UrlWatermarkText))]
    [NotifyPropertyChangedFor(nameof(UrlHelperText))]
    [NotifyPropertyChangedFor(nameof(OutputHelperText))]
    private bool _isPlaylistMode = true;

    [ObservableProperty]
    private string _youtubeUrl = string.Empty;

    [ObservableProperty]
    private string _outputDirectory = string.Empty;

    [ObservableProperty]
    private bool _addToLibrary = true;

    [ObservableProperty]
    private string _statusMessage = "Paste a link and press Download";

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private bool _canStartDownload = true;

    [ObservableProperty]
    private int _currentProgress;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProgressIndeterminate))]
    private int _totalVideos;

    /// <summary>Spinner while the playlist is being read, a real bar once we know how many songs there are.</summary>
    public bool IsProgressIndeterminate => TotalVideos <= 0;

    [ObservableProperty]
    private string _currentVideoTitle = string.Empty;

    [ObservableProperty]
    private ObservableCollection<string> _downloadLog = new();

    /// <summary>Folder of the last finished batch, for the "Open folder" button.</summary>
    [ObservableProperty]
    private string _completedOutputDirectory = string.Empty;

    public string UrlLabelText => IsPlaylistMode ? "YouTube Playlist URL" : "YouTube Video URL(s)";

    public string UrlWatermarkText => IsPlaylistMode
        ? "https://www.youtube.com/playlist?list=..."
        : "https://www.youtube.com/watch?v=... (one per line or comma-separated)";

    public string UrlHelperText => IsPlaylistMode
        ? "The playlist is saved in its own subfolder and shows up as a playlist in the sidebar."
        : "Paste one or more video URLs, separated by newlines or commas.";

    public string OutputHelperText => IsPlaylistMode
        ? "A subfolder named after the playlist is created here. Re-running a playlist only downloads new songs."
        : "Songs are saved directly into this folder.";

    public string FooterText =>
        $"WebM (M4A fallback)  ·  {YouTubeDownloadService.DefaultParallelism} at a time, no waiting between songs";

    /// <summary>Design-time only.</summary>
    public DownloadWindowViewModel() : this(new SettingsService(), null)
    {
    }

    /// <param name="settingsService">The app's shared settings, so the remembered folder survives other saves.</param>
    /// <param name="importToLibrary">Called after each batch so the songs land in the library without copying paths.</param>
    public DownloadWindowViewModel(SettingsService settingsService, Func<DownloadResult, Task>? importToLibrary)
    {
        _settingsService = settingsService;
        _importToLibrary = importToLibrary;
        _downloadService = new YouTubeDownloadService();

        _downloadService.ProgressChanged += OnDownloadProgressChanged;
        _downloadService.DownloadCompleted += OnDownloadCompleted;
        _downloadService.DownloadError += OnDownloadError;

        var settings = _settingsService.Settings;
        OutputDirectory = ResolveDefaultFolder(settings.DownloadFolderPath, settings.MusicFolderPath);
        AddToLibrary = settings.AddDownloadsToLibrary;
    }

    /// <summary>Last used download folder, else the main music folder, else the OS Music folder.</summary>
    private static string ResolveDefaultFolder(string? lastUsed, string? musicFolder)
    {
        if (!string.IsNullOrWhiteSpace(lastUsed) && Directory.Exists(lastUsed)) return lastUsed;
        if (!string.IsNullOrWhiteSpace(musicFolder) && Directory.Exists(musicFolder)) return musicFolder;

        var osMusic = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        return string.IsNullOrEmpty(osMusic)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Music")
            : osMusic;
    }

    /// <summary>Called by the view after the folder picker; remembered for next time.</summary>
    public void SetOutputDirectory(string path)
    {
        OutputDirectory = path;
        SavePreferences();
    }

    partial void OnAddToLibraryChanged(bool value) => SavePreferences();

    private void SavePreferences()
    {
        // The constructor sets AddToLibrary before anything is chosen; don't write settings for that
        if (string.IsNullOrEmpty(OutputDirectory)) return;
        _settingsService.UpdateDownloadPreferences(OutputDirectory, AddToLibrary);
    }

    partial void OnYoutubeUrlChanged(string value)
    {
        // Pasting a link switches to the matching mode, so the radio buttons rarely need touching
        if (string.IsNullOrWhiteSpace(value) || value.Contains('\n') || value.Contains(',')) return;

        if (value.Contains("youtube.com/playlist", StringComparison.OrdinalIgnoreCase))
            IsPlaylistMode = true;
        else if (value.Contains("youtu.be/", StringComparison.OrdinalIgnoreCase)
                 || (value.Contains("watch?v=", StringComparison.OrdinalIgnoreCase)
                     && !value.Contains("list=", StringComparison.OrdinalIgnoreCase)))
            IsPlaylistMode = false;
    }

    [RelayCommand]
    private async Task StartDownloadAsync()
    {
        if (string.IsNullOrWhiteSpace(YoutubeUrl))
        {
            StatusMessage = IsPlaylistMode ? "Please enter a YouTube playlist URL" : "Please enter YouTube video URL(s)";
            return;
        }

        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            StatusMessage = "Please choose a download folder";
            return;
        }

        if (IsPlaylistMode && !YoutubeUrl.Contains("list=", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "That doesn't look like a playlist link (it should contain 'list=')";
            return;
        }

        if (!IsPlaylistMode && !YoutubeUrl.Contains("youtube.com", StringComparison.OrdinalIgnoreCase)
                            && !YoutubeUrl.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage = "Please provide valid YouTube video URL(s)";
            return;
        }

        try
        {
            IsDownloading = true;
            CanStartDownload = false;
            CurrentProgress = 0;
            TotalVideos = 0;
            CurrentVideoTitle = string.Empty;
            CompletedOutputDirectory = string.Empty;
            DownloadLog.Clear();

            _cancellationTokenSource = new CancellationTokenSource();
            var token = _cancellationTokenSource.Token;

            SavePreferences();
            AddLog($"Saving to: {OutputDirectory}");

            var result = IsPlaylistMode
                ? await _downloadService.DownloadPlaylistAsync(YoutubeUrl, OutputDirectory, token)
                : await _downloadService.DownloadVideosAsync(YoutubeUrl, OutputDirectory, token);

            if (result == null) return;

            CompletedOutputDirectory = result.OutputDirectory;

            if (AddToLibrary && _importToLibrary != null && result.SavedFiles.Count > 0)
            {
                AddLog("Adding to your library...");
                await _importToLibrary(result);
                AddLog(result.IsPlaylist
                    ? $"✓ Added to library as playlist '{Path.GetFileName(result.OutputDirectory)}'"
                    : "✓ Added to library");
                StatusMessage += " Added to your library.";
            }

            if (!result.Cancelled)
            {
                // Done with this link; leave the box ready for the next one
                YoutubeUrl = string.Empty;
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Error: {ex.Message}";
            AddLog($"ERROR: {ex.Message}");
        }
        finally
        {
            IsDownloading = false;
            CanStartDownload = true;
            CurrentVideoTitle = string.Empty;
            _cancellationTokenSource?.Dispose();
            _cancellationTokenSource = null;
        }
    }

    [RelayCommand]
    private void CancelDownload()
    {
        if (_cancellationTokenSource != null && !_cancellationTokenSource.IsCancellationRequested)
        {
            StatusMessage = "Cancelling download...";
            AddLog("Download cancelled by user");
            _cancellationTokenSource.Cancel();
        }
    }

    [RelayCommand]
    private void ClearLog()
    {
        DownloadLog.Clear();
        StatusMessage = "Paste a link and press Download";
        CurrentProgress = 0;
        TotalVideos = 0;
        CurrentVideoTitle = string.Empty;
        CompletedOutputDirectory = string.Empty;
    }

    private void OnDownloadProgressChanged(object? sender, DownloadProgressEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            StatusMessage = e.Message;

            // -1 means "no change" (e.g. a retry notice from one of the parallel downloads)
            if (e.CurrentIndex >= 0) CurrentProgress = e.CurrentIndex;
            if (e.TotalCount >= 0) TotalVideos = e.TotalCount;
            if (e.CurrentVideoTitle != null) CurrentVideoTitle = e.CurrentVideoTitle;

            if (!string.IsNullOrEmpty(e.OutputPath))
            {
                CompletedOutputDirectory = e.OutputPath;
            }

            if (!string.IsNullOrEmpty(e.Message))
            {
                AddLog(e.Message);
            }
        });
    }

    private void OnDownloadCompleted(object? sender, DownloadCompletedEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // Downloads run in parallel, so completions can arrive out of order; never move the counter backwards
            CurrentProgress = Math.Max(CurrentProgress, e.CompletedCount);
            AddLog($"✓ Completed: {e.VideoTitle} ({e.CompletedCount}/{e.TotalCount})");
        });
    }

    private void OnDownloadError(object? sender, DownloadErrorEventArgs e)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var message = string.IsNullOrEmpty(e.VideoTitle)
                ? $"✗ Error: {e.ErrorMessage}"
                : $"✗ Failed '{e.VideoTitle}': {e.ErrorMessage}";

            AddLog(message);
            StatusMessage = e.ErrorMessage;
        });
    }

    private void AddLog(string message)
    {
        var timestamp = DateTime.Now.ToString("HH:mm:ss");
        DownloadLog.Add($"[{timestamp}] {message}");

        // Keep log size reasonable
        while (DownloadLog.Count > 200)
        {
            DownloadLog.RemoveAt(0);
        }
    }

    public void Dispose()
    {
        _downloadService.ProgressChanged -= OnDownloadProgressChanged;
        _downloadService.DownloadCompleted -= OnDownloadCompleted;
        _downloadService.DownloadError -= OnDownloadError;

        _cancellationTokenSource?.Cancel();
        _cancellationTokenSource?.Dispose();
    }
}
