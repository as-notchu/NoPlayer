using System;
using System.Collections.Generic;
using System.IO;

namespace MusicPlayer.Models;

public class AppSettings
{
    public string MusicFolderPath { get; set; } = GetDefaultMusicFolder();
    public List<string> MusicDirectories { get; set; } = new();
    public double Volume { get; set; } = 1.0;
    public bool ShuffleEnabled { get; set; }
    public bool RepeatEnabled { get; set; }
    public bool RepeatOneEnabled { get; set; }
    public List<SavedPlaylist> CustomPlaylists { get; set; } = new();

    /// <summary>Last folder the YouTube downloader saved into; null means "use the main music folder".</summary>
    public string? DownloadFolderPath { get; set; }

    /// <summary>Whether finished YouTube downloads are added to the library (and rescanned) automatically.</summary>
    public bool AddDownloadsToLibrary { get; set; } = true;

    private static string GetDefaultMusicFolder()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
    }

    public static string SettingsFilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "MusicPlayer",
            "settings.json"
        );
}
