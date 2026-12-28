using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using birdy.Core;
using Microsoft.Data.Sqlite;

namespace birdy;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private readonly CredentialStore _credentials = new();
    private ObservableCollection<RecordingItem> _videos = [];
    private ObservableCollection<RecordingItem> _photos = [];
    private AppSettings _settings = new();
    private RecordingLibrary? _library;
    private CancellationTokenSource? _download;
    private RecordingItem? _shown;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => LoadSettings();
    }

    private RecordingItem? SelectedItem =>
        (MediaTabs.SelectedIndex == 0 ? VideoList : PhotoList).SelectedItem as RecordingItem;

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _download?.Cancel();
        VideoPanel.Shutdown();
    }

    private void LoadSettings()
    {
        try
        {
            _settings = AppSettings.Load(AppSettings.DefaultPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            SetStatus("De instellingen zijn niet te lezen. Vul ze opnieuw in via Instellingen.");
            return;
        }

        OpenLibrary();
    }

    private void OpenLibrary()
    {
        _library = null;
        _videos = [];
        _photos = [];

        try
        {
            var library = new RecordingLibrary(_settings.LibraryFolder);
            _videos = new(library.GetDownloaded(MediaType.Video).Select(stored => new RecordingItem(stored)));
            _photos = new(library.GetDownloaded(MediaType.Photo).Select(stored => new RecordingItem(stored)));
            _library = library;
            SetStatus($"{_videos.Count} video's en {_photos.Count} foto's");
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStatus($"De map met opnames is niet te openen: {exception.Message}");
        }

        ShowList("VideosView", _videos);
        ShowList("PhotosView", _photos);
        ShowSelected();
    }

    private void ShowList(string viewKey, ObservableCollection<RecordingItem> items)
    {
        var view = (CollectionViewSource)Resources[viewKey];
        view.Source = items;

        // Without this the first recording would be selected, and a video would start by itself.
        view.View.MoveCurrentToPosition(-1);
    }

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        if (_library is null || _settings.CameraHost.Length == 0 || _credentials.Load() is null)
        {
            ShowSettings();
        }

        if (_library is null || _settings.CameraHost.Length == 0 || _credentials.Load() is not { } login)
        {
            return;
        }

        var camera = new Camera(new CameraOptions
        {
            Host = _settings.CameraHost,
            Port = _settings.CameraPort,
            UserName = login.UserName,
            Password = login.Password,
        });
        var downloader = new Downloader(camera, _library);
        var progress = new Progress<DownloadStatus>(ShowProgress);
        using var source = new CancellationTokenSource();
        _download = source;
        SetDownloading(true);
        string status;

        try
        {
            // On another thread, because the library reads and writes files without async.
            await Task.Run(() => downloader.RunAsync(progress, source.Token));
            status = "Gestopt";
        }
        catch (OperationCanceledException)
        {
            status = "Gestopt";
        }
        catch (CameraLoginException)
        {
            status = "De camera weigert de inlognaam of het wachtwoord. Controleer ze bij Instellingen.";
        }
        catch (DiskFullException)
        {
            status = "Gestopt: er is minder dan 5 GB vrij op de schijf.";
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            status = $"Gestopt: opslaan lukt niet. {exception.Message}";
        }

        _download = null;
        SetDownloading(false);
        SetStatus(status);
    }

    private void ShowProgress(DownloadStatus status)
    {
        if (status.Saved is { } saved)
        {
            (saved.Recording.Media == MediaType.Video ? _videos : _photos).Add(new RecordingItem(saved));
        }

        // A report can still arrive after stopping.
        if (_download is null || _download.IsCancellationRequested)
        {
            return;
        }

        SetStatus(status.State switch
        {
            DownloadState.Listing => "Lijst met opnames opvragen…",
            DownloadState.Downloading => $"Ophalen: {status.Completed} van {status.Total}",
            DownloadState.UpToDate when status.Completed < status.Total =>
                $"{status.Completed} van {status.Total} opgehaald, de rest wordt later opnieuw geprobeerd",
            DownloadState.UpToDate => $"Bijgewerkt om {DateTime.Now:HH:mm}",
            DownloadState.Unreachable => "De camera slaapt of is niet bereikbaar. birdy blijft het proberen…",
            _ => $"De camera gaf een fout, birdy probeert het later opnieuw. {status.Error?.Message}",
        });
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        SetStatus("Stoppen…");
        _download?.Cancel();
    }

    private void FavoriteButton_Changed(object sender, RoutedEventArgs e)
    {
        var isFavorite = FavoriteButton.IsChecked == true;

        // Selecting another recording also changes the button; then there is nothing to save.
        if (_library is null || SelectedItem is not { } item || item.IsFavorite == isFavorite)
        {
            return;
        }

        try
        {
            _library.SetFavorite(item.Recording, isFavorite);
            item.IsFavorite = isFavorite;
        }
        catch (SqliteException exception)
        {
            SetStatus($"De favoriet is niet opgeslagen: {exception.Message}");
        }

        FavoriteButton.IsChecked = item.IsFavorite;
    }

    private void FolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_library is not null)
        {
            Process.Start(new ProcessStartInfo(Path.GetFullPath(_settings.LibraryFolder)) { UseShellExecute = true })?.Dispose();
        }
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e) => ShowSettings();

    private void ShowSettings()
    {
        var window = new SettingsWindow(_settings, _credentials) { Owner = this };

        if (window.ShowDialog() == true)
        {
            _settings = window.Settings;
            OpenLibrary();
        }
    }

    // The event of the lists bubbles up to the tabs, so this handles both.
    private void Selection_Changed(object sender, SelectionChangedEventArgs e) => ShowSelected();

    private void ShowSelected()
    {
        var item = SelectedItem;
        FavoriteButton.IsEnabled = item is not null;
        FavoriteButton.IsChecked = item?.IsFavorite ?? false;

        if (item == _shown)
        {
            return;
        }

        _shown = item;
        PhotoImage.Source = null;
        VideoPanel.Stop();
        var isVideo = item?.Recording.Media == MediaType.Video;

        if (item is not null && !File.Exists(item.Path))
        {
            SetStatus($"Het bestand is niet gevonden: {item.Path}");
            item = null;
        }

        if (item is not null && isVideo)
        {
            VideoPanel.Play(item.Path);
        }
        else if (item is not null)
        {
            item = ShowPhoto(item.Path) ? item : null;
        }

        VideoPanel.Visibility = item is not null && isVideo ? Visibility.Visible : Visibility.Hidden;
        PhotoImage.Visibility = item is not null && !isVideo ? Visibility.Visible : Visibility.Collapsed;
        HintText.Visibility = item is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool ShowPhoto(string path)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad; // Do not keep the file open.
            image.UriSource = new Uri(path);
            image.EndInit();
            PhotoImage.Source = image;

            return true;
        }
        catch (Exception exception) when (exception is IOException or NotSupportedException or FileFormatException)
        {
            SetStatus($"De foto is niet te openen: {exception.Message}");

            return false;
        }
    }

    private void SetDownloading(bool isDownloading)
    {
        DownloadButton.IsEnabled = !isDownloading;
        StopButton.IsEnabled = isDownloading;
        SettingsButton.IsEnabled = !isDownloading;
    }

    private void SetStatus(string text) => StatusText.Content = text;

    private static bool IsStorageError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SqliteException or ArgumentException or NotSupportedException;
}
