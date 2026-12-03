using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MusicPlayer.Services;
using MusicPlayer.Services.YouTube;
using MusicPlayer.ViewModels;

namespace MusicPlayer.Views;

public partial class DownloadWindow : Window
{
    /// <summary>Designer / previewer only.</summary>
    public DownloadWindow() : this(new SettingsService(), null)
    {
    }

    public DownloadWindow(SettingsService settingsService, Func<DownloadResult, Task>? importToLibrary)
    {
        InitializeComponent();
        DataContext = new DownloadWindowViewModel(settingsService, importToLibrary);
    }

    private async void BrowseOutput_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DownloadWindowViewModel viewModel) return;

        // Open the picker where the current folder is, so "one level up / down" is a single click
        IStorageFolder? start = null;
        if (Directory.Exists(viewModel.OutputDirectory))
        {
            start = await StorageProvider.TryGetFolderFromPathAsync(viewModel.OutputDirectory);
        }

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Choose where downloaded songs are saved",
            AllowMultiple = false,
            SuggestedStartLocation = start
        });

        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            viewModel.SetOutputDirectory(path);
        }
    }

    private async void OpenFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not DownloadWindowViewModel viewModel) return;

        var path = viewModel.CompletedOutputDirectory;
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;

        // Opens Finder / Explorer / the file manager at the folder
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(path));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (DataContext is DownloadWindowViewModel viewModel)
        {
            viewModel.Dispose();
        }
    }
}
