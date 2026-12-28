using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using birdy.Core;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace birdy;

/// <summary>
/// Interaction logic for MainWindow.xaml
/// </summary>
public partial class MainWindow : Window
{
    private const string DefaultHint = "Kies links een video of foto";

    // Long enough to walk through the list with the arrow keys without asking the camera for every recording.
    private static readonly TimeSpan FetchDelay = TimeSpan.FromMilliseconds(300);

    private static readonly TimeSpan LiveRetryDelay = TimeSpan.FromSeconds(2);

    private readonly CredentialStore _credentials = new();
    private ObservableCollection<RecordingItem> _videos = [];
    private ObservableCollection<RecordingItem> _photos = [];
    private AppSettings _settings = new();
    private RecordingLibrary? _library;
    private Downloader? _downloader;
    private ThumbnailLoader? _thumbnails;
    private ServerBackend? _server;
    private CancellationTokenSource? _serverPoll;
    private CancellationTokenSource? _refresh;
    private CancellationTokenSource? _fetch;
    private CancellationTokenSource? _downloadNew;
    private DownloadState? _downloadNewState;
    private CancellationTokenSource? _live;
    private LiveServer? _liveServer;
    private RecordingItem? _shown;
    private DateOnly _day = DateOnly.FromDateTime(DateTime.Today);
    private DateOnly _month = DateOnly.FromDateTime(DateTime.Today);

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            ShowCalendar();
            LoadSettings();
        };
    }

    private ListBox CurrentList => MediaTabs.SelectedIndex == 0 ? VideoList : PhotoList;

    /// <summary>What the calendar leads to: the current tab with the filters, newest first.</summary>
    private List<RecordingItem> ShownItems =>
        (MediaTabs.SelectedIndex == 0 ? _videos : _photos).Where(IsShown).OrderByDescending(item => item.BeginTime).ToList();

    private bool ShowsAllDays => OnlyFavoritesBox.IsChecked == true;

    private RecordingItem? SelectedItem => CurrentList.SelectedItem as RecordingItem;

    private List<RecordingItem> SelectedFiles =>
        CurrentList.SelectedItems.Cast<RecordingItem>().Where(item => item.Path is not null).ToList();

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        _refresh?.Cancel();
        _fetch?.Cancel();
        _downloadNew?.Cancel();
        _serverPoll?.Cancel();
        StopLive();
        _thumbnails?.Dispose();
        _server?.Dispose();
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
        _downloadNew?.Cancel();
        _serverPoll?.Cancel();
        _serverPoll = null;
        _library = null;
        _downloader = null;
        _thumbnails?.Dispose();
        _thumbnails = null;
        _server?.Dispose();
        _server = null;
        _videos = [];
        _photos = [];

        if (_settings.ServerAddress.Length > 0)
        {
            OpenServer(_settings.ServerAddress);
        }
        else
        {
            OpenLocalLibrary();
        }

        ShowNewestDay();
        ((CollectionViewSource)Resources["VideosView"]).Source = _videos;
        ((CollectionViewSource)Resources["PhotosView"]).Source = _photos;
        ShowCalendar();
        ShowSelected();

        // In server mode the server fetches new recordings, so the app does not reach for the camera itself,
        // and there is no local folder to open: the recordings live on the server.
        DownloadNewButton.Visibility = _server is null ? Visibility.Visible : Visibility.Collapsed;
        DownloadNewButton.IsChecked = _server is null && _settings.DownloadNew;
        FolderButton.Visibility = _server is null ? Visibility.Visible : Visibility.Collapsed;

        if (_server is null && _settings.DownloadNew)
        {
            _ = DownloadNewAsync();
        }
    }

    private void OpenLocalLibrary()
    {
        try
        {
            var library = new RecordingLibrary(_settings.LibraryFolder);
            _thumbnails = new ThumbnailLoader(library);
            _videos = new(library.GetRecordings(MediaType.Video).Select(CreateItem));
            _photos = new(library.GetRecordings(MediaType.Photo).Select(CreateItem));
            _library = library;
            SetStatus(CountText() + OnCameraText());
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStatus($"De map met opnames is niet te openen: {exception.Message}");
        }
    }

    private void OpenServer(string address)
    {
        try
        {
            _server = new ServerBackend(address);
        }
        catch (Exception exception) when (exception is UriFormatException or ArgumentException)
        {
            SetStatus("Het serveradres klopt niet. Pas het aan bij Instellingen.");
            return;
        }

        SetStatus("Verbinden met de server…");
        _serverPoll = new CancellationTokenSource();
        _ = PollServerAsync(_server, _serverPoll.Token);
    }

    /// <summary>Keeps the list and the status line in step with the server until the folder or address changes.</summary>
    private async Task PollServerAsync(ServerBackend server, CancellationToken cancellationToken)
    {
        var isFirst = true;

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await SyncServerListAsync(server, isFirst, cancellationToken);
                var status = await server.GetStatusAsync(cancellationToken);

                if (_server == server)
                {
                    ShowServerStatus(status);
                }

                isFirst = false;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (IsServerError(exception))
            {
                if (_server == server && isFirst)
                {
                    SetStatus($"De server is niet bereikbaar: {exception.Message}");
                }
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task SyncServerListAsync(ServerBackend server, bool isFirst, CancellationToken cancellationToken)
    {
        var videos = await server.GetListAsync(MediaType.Video, cancellationToken);
        var photos = await server.GetListAsync(MediaType.Photo, cancellationToken);

        if (_server != server)
        {
            return;
        }

        MergeServerList(_videos, videos);
        MergeServerList(_photos, photos);

        if (isFirst)
        {
            ShowNewestDay();
            RefreshLists();
            ShowSelected();
        }

        ShowCalendar();
        ShowPosition();
    }

    // Updates the rows in place so the list does not flicker and the selection is kept.
    private void MergeServerList(ObservableCollection<RecordingItem> collection, List<StoredRecording> fresh)
    {
        var byName = collection.ToDictionary(item => item.Recording.FileName);

        foreach (var stored in fresh)
        {
            if (byName.TryGetValue(stored.Recording.FileName, out var item))
            {
                item.IsFavorite = stored.IsFavorite;
                item.IsHidden = stored.IsHidden;

                // Only when it really changes, because the setter asks for the thumbnail again.
                if (item.Path != stored.Path)
                {
                    item.Path = stored.Path;
                }
            }
            else
            {
                collection.Add(CreateItem(stored));
            }
        }
    }

    private void ShowServerStatus(StatusDto status)
    {
        if (_refresh is not null || _fetch is not null)
        {
            return; // A fetch or refresh shows its own message.
        }

        var onCamera = status.OnCamera > 0 ? $" Nog {status.OnCamera} op de camera." : "";

        SetStatus(status.State switch
        {
            "Downloading" => $"De server haalt op… {status.Completed} van {status.Total}. {CountText()}",
            "Unreachable" => $"De camera slaapt. De server haalt nieuwe opnames zodra hij wakker is.{onCamera} {CountText()}",
            "Listing" => $"De server kijkt wat er op de camera staat… {CountText()}",
            _ => CountText() + onCamera,
        });
    }

    private async void RequestServerThumbnail(RecordingItem item)
    {
        if (_server is not { } server)
        {
            return;
        }

        try
        {
            if (await server.GetThumbnailAsync(item.Recording.FileName, CancellationToken.None) is { } bytes && _server == server)
            {
                item.Thumbnail = ImageFromBytes(bytes);
            }
        }
        catch (Exception exception) when (IsServerError(exception))
        {
            // A row without a thumbnail still works.
        }
    }

    private static BitmapImage ImageFromBytes(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();

        return image;
    }

    private RecordingItem CreateItem(StoredRecording stored) =>
        new(stored, _server is null ? item => _thumbnails?.Request(item) : RequestServerThumbnail);

    private Downloader? GetDownloader()
    {
        if (_downloader is null && _library is not null && GetCameraOptions() is { } options)
        {
            _downloader = new Downloader(new Camera(options), _library);
        }

        return _downloader;
    }

    private CameraOptions? GetCameraOptions() =>
        _settings.CameraHost.Length > 0 && _credentials.Load() is { } login
            ? new CameraOptions
            {
                Host = _settings.CameraHost,
                Port = _settings.CameraPort,
                UserName = login.UserName,
                Password = login.Password,
            }
            : null;

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        if (_server is { } server)
        {
            SetRefreshing(true);

            try
            {
                await SyncServerListAsync(server, isFirst: false, CancellationToken.None);
                SetStatus($"Bijgewerkt om {DateTime.Now:HH:mm}: {CountText()}");
            }
            catch (Exception exception) when (IsServerError(exception))
            {
                SetStatus($"De server is niet bereikbaar: {exception.Message}");
            }

            SetRefreshing(false);
            return;
        }

        if (GetDownloader() is null)
        {
            ShowSettings();
        }

        if (GetDownloader() is not { } downloader)
        {
            return;
        }

        var progress = new Progress<DownloadStatus>(ShowProgress);
        using var source = new CancellationTokenSource();
        _refresh = source;
        SetRefreshing(true);
        string status;

        try
        {
            await Task.Run(() => downloader.RefreshAsync(progress, source.Token));
            status = $"Bijgewerkt om {DateTime.Now:HH:mm}: {CountText()}";
        }
        catch (OperationCanceledException)
        {
            status = $"Gestopt: {CountText()}";
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            status = Describe(exception);
        }

        _refresh = null;
        SetRefreshing(false);
        SetStatus(status);
    }

    private void DownloadNewButton_Click(object sender, RoutedEventArgs e)
    {
        var isOn = DownloadNewButton.IsChecked == true;

        if (isOn && GetDownloader() is null)
        {
            ShowSettings();
            isOn = GetDownloader() is not null;
            DownloadNewButton.IsChecked = isOn; // Without a camera the choice stays off.
        }

        _settings = _settings with { DownloadNew = isOn };
        _downloadNew?.Cancel();

        try
        {
            _settings.Save(AppSettings.DefaultPath);
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStatus($"De keuze is niet te bewaren: {exception.Message}");
        }

        if (isOn)
        {
            _ = DownloadNewAsync();
        }
        else
        {
            SetStatus(CountText());
        }
    }

    /// <summary>Downloads new recordings whenever the camera is awake, until it is cancelled.</summary>
    private async Task DownloadNewAsync()
    {
        if (GetDownloader() is not { } downloader)
        {
            return;
        }

        using var source = new CancellationTokenSource();
        _downloadNew = source;
        _downloadNewState = null;
        var library = _library;
        var progress = new Progress<DownloadStatus>(status =>
        {
            // After another folder was chosen, a late report is not about this list.
            if (_library == library)
            {
                AddFound(status);
                ShowSaved(status.Saved);
                ShowDownloadNewStatus(status, isRunning: _downloadNew == source);
            }
        });

        try
        {
            await Task.Run(() => downloader.RunAsync(progress, source.Token, onlyNew: true));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            if (_downloadNew == source)
            {
                DownloadNewButton.IsChecked = false; // The saved choice stays on, so birdy tries again at the next start.
                SetStatus($"{Describe(exception)} Nieuwe opnames ophalen is gestopt.");
            }
        }
        finally
        {
            if (_downloadNew == source)
            {
                _downloadNew = null;
            }
        }
    }

    private void ShowDownloadNewStatus(DownloadStatus status, bool isRunning)
    {
        // A sleeping camera is tried every few seconds; that must not cover other messages again and again.
        if (!isRunning || _refresh is not null || status.State == DownloadState.Listing
            || (status.State == DownloadState.Unreachable && _downloadNewState == DownloadState.Unreachable))
        {
            return;
        }

        _downloadNewState = status.State;
        SetStatus(status.State switch
        {
            DownloadState.Unreachable =>
                $"De camera slaapt. Nieuwe opnames komen vanzelf zodra hij wakker is.{OnCameraText()} {CountText()}",
            DownloadState.Downloading => $"Nieuwe opnames ophalen… {status.Completed} van {status.Total}",
            DownloadState.Failed when status.Error is { } error => Describe(error),
            _ => $"Bijgewerkt om {DateTime.Now:HH:mm}: {CountText()}",
        });
    }

    private void ShowSaved(StoredRecording? saved)
    {
        if (saved is null || (saved.Recording.Media == MediaType.Video ? _videos : _photos)
            .FirstOrDefault(item => item.Recording.FileName == saved.Recording.FileName) is not { } item)
        {
            return;
        }

        item.Path = saved.Path;
        DeleteButton.IsEnabled = SelectedFiles.Count > 0;

        // The user was waiting for this one, so it does not have to be downloaded again.
        if (item == _shown && _fetch is { } fetch)
        {
            _fetch = null;
            fetch.Cancel();
            ShowFile(saved.Recording.Media, saved.Path!);
        }
    }

    private void AddFound(DownloadStatus status)
    {
        if (status.Found is not { Count: > 0 } found)
        {
            return;
        }

        var isFirst = _videos.Count + _photos.Count == 0;

        foreach (var recording in found)
        {
            (recording.Media == MediaType.Video ? _videos : _photos)
                .Add(CreateItem(new StoredRecording(recording, Path: null, IsFavorite: false)));
        }

        if (isFirst)
        {
            ShowNewestDay();
            RefreshLists();
        }

        ShowCalendar();
        ShowPosition();
    }

    private void ShowProgress(DownloadStatus status)
    {
        AddFound(status);

        // A report can still arrive after stopping.
        if (_refresh is { IsCancellationRequested: false })
        {
            SetStatus(status.State == DownloadState.Unreachable
                ? "De camera slaapt of is niet bereikbaar. birdy blijft het proberen…"
                : $"Lijst met opnames opvragen… {CountText()}");
        }
    }

    private string CountText()
    {
        var videos = _videos.Count(IsShown);
        var photos = _photos.Count(IsShown);
        var notShown = _videos.Count + _photos.Count - videos - photos;

        return $"{videos} video's en {photos} foto's" + (notShown > 0 ? $" ({notShown} opnames niet getoond)" : "");
    }

    // Recordings the user can see in the list but that are still only on the camera.
    private int PendingOnCamera() => _videos.Concat(_photos).Count(item => item.Path is null && IsShown(item));

    private string OnCameraText() =>
        PendingOnCamera() is > 0 and var pending
            ? $" Er staan nog {pending} opnames op de camera; maak hem wakker met de iCSee-app om ze op te halen."
            : "";

    // A favorite stays visible when it was recorded during the live view, but not when the user hides it.
    private bool IsShown(RecordingItem item) =>
        (ShowHiddenButton.IsChecked == true || !item.IsHidden)
        && (OnlyFavoritesBox.IsChecked != true || item.IsFavorite)
        && (ShowLiveRecordingsButton.IsChecked == true
            || item.IsFavorite
            || item.Recording.Trigger != RecordingTrigger.LiveView);

    private void RecordingsView_Filter(object sender, FilterEventArgs e) =>
        e.Accepted = e.Item is RecordingItem item && (ShowsAllDays || item.Date == _day) && IsShown(item);

    private void FilterButton_Changed(object sender, RoutedEventArgs e) => RefreshLists();

    private void RefreshLists()
    {
        ((CollectionViewSource)Resources["VideosView"]).View.Refresh();
        ((CollectionViewSource)Resources["PhotosView"]).View.Refresh();
        ShowCalendar();
        ShowPosition();

        // While the list is being updated, the next report shows the new numbers.
        if (_refresh is null)
        {
            SetStatus(CountText());
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        SetStatus("Stoppen…");
        _refresh?.Cancel();
    }

    private void LiveButton_Changed(object sender, RoutedEventArgs e)
    {
        if (LiveButton.IsChecked != true)
        {
            StopLive();
        }
        else if (_live is null)
        {
            _ = StartLiveAsync();
        }
    }

    private async Task StartLiveAsync()
    {
        if (GetCameraOptions() is null)
        {
            ShowSettings();
        }

        if (GetCameraOptions() is not null && !File.Exists(_settings.Go2RtcPath))
        {
            ChooseGo2Rtc();
        }

        if (GetCameraOptions() is not { } options || !File.Exists(_settings.Go2RtcPath))
        {
            LiveButton.IsChecked = false;
            SetStatus("Voor livebeeld zijn de gegevens van de camera en het programma go2rtc nodig. Zie Instellingen.");
            return;
        }

        VideoList.SelectedItem = null;
        PhotoList.SelectedItem = null;
        ShowHint("Livebeeld starten…");
        using var source = new CancellationTokenSource();
        _live = source;
        LiveButton.IsChecked = true; // Saving the settings turned it off.
        ShowPosition();

        try
        {
            var path = _settings.Go2RtcPath;
            var server = await Task.Run(() => LiveServer.StartAsync(path, options, source.Token));

            if (_live != source)
            {
                server.Dispose();
                return;
            }

            _liveServer = server;
            VideoPanel.PlayLive(server.Address);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException
            or UnauthorizedAccessException)
        {
            if (_live == source)
            {
                StopLive();
                ShowHint($"Het livebeeld start niet: {exception.Message}");
            }
        }
    }

    private void ChooseGo2Rtc()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Livebeeld heeft het programma go2rtc nodig. Kies go2rtc.exe",
            Filter = "Programma's|*.exe",
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        _settings = _settings with { Go2RtcPath = dialog.FileName };

        try
        {
            _settings.Save(AppSettings.DefaultPath);
        }
        catch (Exception exception) when (IsStorageError(exception))
        {
            SetStatus($"De keuze is niet te bewaren: {exception.Message}");
        }
    }

    private void StopLive()
    {
        if (_live is not { } live)
        {
            return;
        }

        _live = null;

        // After the server started, the source is disposed and there is nothing left to cancel.
        if (_liveServer is null)
        {
            live.Cancel();
        }

        _liveServer?.Dispose();
        _liveServer = null;
        LiveButton.IsChecked = false;
        ShowPosition();
        ShowHint(DefaultHint); // Also stops the player, so it does not report that the stream ended.
    }

    private void VideoPanel_LiveStarted(object? sender, EventArgs e)
    {
        HintText.Visibility = Visibility.Collapsed;
        VideoPanel.Visibility = Visibility.Visible;
    }

    // The camera is often away for a few seconds, also when it is awake, so keep trying until the user stops.
    private async void VideoPanel_LiveEnded(object? sender, EventArgs e)
    {
        if (_liveServer is not { } server)
        {
            return;
        }

        ShowHint("De camera slaapt of is niet bereikbaar.\nbirdy blijft het proberen. Duurt het lang, maak hem dan wakker met de app van de camera.");
        await Task.Delay(LiveRetryDelay);

        if (_liveServer == server)
        {
            VideoPanel.PlayLive(server.Address);
        }
    }

    private async void FavoriteButton_Changed(object sender, RoutedEventArgs e)
    {
        var isFavorite = FavoriteButton.IsChecked == true;

        // Selecting another recording also changes the button; then there is nothing to save.
        if (SelectedItem is not { } item || item.IsFavorite == isFavorite)
        {
            return;
        }

        try
        {
            if (_server is { } server)
            {
                await server.SetFavoriteAsync(item.Recording.FileName, isFavorite);
                item.IsFavorite = isFavorite;
            }
            else if (_library is { } library)
            {
                library.SetFavorite(item.Recording, isFavorite);
                item.IsFavorite = isFavorite;
            }
            else
            {
                return;
            }
        }
        catch (Exception exception) when (exception is SqliteException || IsServerError(exception))
        {
            SetStatus($"De favoriet is niet opgeslagen: {exception.Message}");
        }

        FavoriteButton.IsChecked = item.IsFavorite;

        if (!IsShown(item))
        {
            RefreshLists();
        }
    }

    private async void HideButton_Click(object sender, RoutedEventArgs e)
    {
        var items = CurrentList.SelectedItems.Cast<RecordingItem>().ToList();
        var isHidden = !items.All(item => item.IsHidden);

        if (_server is null && _library is null)
        {
            return;
        }

        CurrentList.UnselectAll();

        try
        {
            foreach (var item in items)
            {
                if (_server is { } server)
                {
                    await server.SetHiddenAsync(item.Recording.FileName, isHidden);
                }
                else
                {
                    _library!.SetHidden(item.Recording, isHidden);
                }

                item.IsHidden = isHidden;
            }

            RefreshLists();
        }
        catch (Exception exception) when (exception is SqliteException || IsServerError(exception))
        {
            RefreshLists();
            SetStatus($"Verbergen lukt niet: {exception.Message}");
        }
    }

    private void List_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete && DeleteButton.IsEnabled)
        {
            e.Handled = true;
            DeleteButton_Click(sender, e);
        }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var items = SelectedFiles;
        var what = items.Count == 1 ? "Dit bestand" : $"Deze {items.Count} bestanden";
        var question = _server is null
            ? what + " van deze computer naar de prullenbak verplaatsen?\n\n"
                + "Op de SD-kaart van de camera verandert er niets. Zolang een opname daar nog staat, kun je hem opnieuw ophalen."
            : what + " van de server verwijderen?\n\n"
                + "Op de SD-kaart van de camera verandert er niets. Zolang een opname daar nog staat, haalt de server hem opnieuw op.";

        if (items.Count > 0 && MessageBox.Show(
            this, question, "Verwijderen", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            == MessageBoxResult.OK)
        {
            _ = DeleteFilesAsync(items);
        }
    }

    private async Task DeleteFilesAsync(IReadOnlyList<RecordingItem> items)
    {
        if (_server is null && _library is null)
        {
            return;
        }

        // Without a selection birdy does not download the recording again right away.
        CurrentList.UnselectAll();
        await VideoPanel.Stop();
        using var files = _thumbnails is { } thumbnails ? await thumbnails.PauseAsync() : null;
        var deleted = 0;

        try
        {
            foreach (var item in items)
            {
                if (_server is { } server)
                {
                    await server.RemoveAsync(item.Recording.FileName);
                    server.RemoveFromCache(item.Recording);
                }
                else
                {
                    if (File.Exists(item.Path))
                    {
                        FileSystem.DeleteFile(item.Path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    }

                    _library!.MarkRemoved(item.Recording);
                }

                item.Path = null;
                deleted++;
            }

            SetStatus(deleted == 1 ? "1 bestand verwijderd" : $"{deleted} bestanden verwijderd");
        }
        catch (Exception exception) when (IsStorageError(exception) || IsServerError(exception) || exception is OperationCanceledException)
        {
            SetStatus($"{deleted} van {items.Count} bestanden verwijderd. {exception.Message}");
        }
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
            StopLive();
            _settings = window.Settings;
            OpenLibrary();
        }
    }

    // The event of the lists bubbles up to the tabs, so this handles both.
    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        // The tabs select the first one while the window is being measured; a calendar filled then gets no height.
        if (!IsLoaded)
        {
            return;
        }

        if (e.OriginalSource == MediaTabs)
        {
            ShowCalendar();
        }

        ShowSelected();
    }

    private void PreviousMonthButton_Click(object sender, RoutedEventArgs e) => ShowMonth(_month.AddMonths(-1));

    private void NextMonthButton_Click(object sender, RoutedEventArgs e) => ShowMonth(_month.AddMonths(1));

    private void ShowMonth(DateOnly month)
    {
        _month = month;
        ShowCalendar();
    }

    private void DayList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DayList.SelectedItem is CalendarDay day && day.Date != _day)
        {
            ShowDay(day.Date);
        }
    }

    private void ShowDay(DateOnly day)
    {
        _day = _month = day;
        RefreshLists();
    }

    private void ShowNewestDay() =>
        _day = _month = ShownItems.FirstOrDefault()?.Date ?? DateOnly.FromDateTime(DateTime.Today);

    private void ShowCalendar()
    {
        var counts = ShownItems.CountBy(item => item.Date).ToDictionary();
        var days = CalendarDay.GetMonth(_month, counts);

        // A new list takes the focus away from the day, so the arrow keys would stop working.
        if (DayList.ItemsSource is not IReadOnlyList<CalendarDay> shown || !shown.SequenceEqual(days))
        {
            DayList.ItemsSource = days;
        }

        DayList.SelectedItem = days.FirstOrDefault(day => day.IsInMonth && day.Date == _day);
        MonthText.Text = _month.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("nl-NL"));
        PreviousMonthButton.IsEnabled = counts.Keys.Any(date => date < days.First(day => day.IsInMonth).Date);
        NextMonthButton.IsEnabled = counts.Keys.Any(date => date > days.Last(day => day.IsInMonth).Date);
        CalendarPanel.Visibility = ShowsAllDays ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OlderButton_Click(object sender, RoutedEventArgs e) => MoveSelection(1);

    private void NewerButton_Click(object sender, RoutedEventArgs e) => MoveSelection(-1);

    // Goes on to another day when this was the first or last recording of the day.
    private void MoveSelection(int offset)
    {
        var items = ShownItems;
        var index = SelectedItem is { } selected ? items.IndexOf(selected) : -1;

        if (index < 0 || index + offset < 0 || index + offset >= items.Count)
        {
            return;
        }

        var item = items[index + offset];

        if (!ShowsAllDays && item.Date != _day)
        {
            ShowDay(item.Date);
        }

        CurrentList.SelectedItem = item;
        CurrentList.ScrollIntoView(item);
    }

    private void ShowPosition()
    {
        var items = ShownItems;
        var index = SelectedItem is { } selected ? items.IndexOf(selected) : -1;
        OlderButton.IsEnabled = index >= 0 && index < items.Count - 1;
        NewerButton.IsEnabled = index > 0;
        EmptyText.Text = ShowsAllDays ? "Nog geen favorieten hier." : "Geen opnames op deze dag. Kies een groene dag in de kalender.";
        EmptyText.Visibility = CurrentList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        TitleText.Text = _live is not null ? "Livebeeld" : SelectedItem?.Title ?? "";
    }

    private void ShowSelected()
    {
        var item = SelectedItem;
        ShowPosition();
        FavoriteButton.IsEnabled = item is not null;
        FavoriteButton.IsChecked = item?.IsFavorite ?? false;
        DeleteButton.IsEnabled = SelectedFiles.Count > 0;
        HideButton.IsEnabled = item is not null;
        HideButton.Content = item is not null && CurrentList.SelectedItems.Cast<RecordingItem>().All(selected => selected.IsHidden)
            ? "Niet meer verbergen"
            : "Verbergen";

        if (item == _shown)
        {
            return;
        }

        _shown = item;
        _fetch?.Cancel();

        if (item is not null)
        {
            StopLive();
        }

        ShowHint(DefaultHint);

        if (item is null)
        {
            return;
        }

        if (File.Exists(item.Path))
        {
            ShowFile(item.Recording.Media, item.Path);
        }
        else
        {
            _ = FetchAsync(item);
        }
    }

    /// <summary>Downloads a recording and shows it, unless another one is selected in the meantime.</summary>
    private async Task FetchAsync(RecordingItem item)
    {
        using var source = new CancellationTokenSource();
        _fetch = source;
        ShowHint(_server is null ? "Ophalen van de camera…" : "Ophalen van de server…");

        try
        {
            await Task.Delay(FetchDelay, source.Token);

            if (_server is { } server)
            {
                await FetchFromServerAsync(server, item, source);
                return;
            }

            if (GetDownloader() is not { } downloader)
            {
                ShowHint("Vul eerst het adres en de inloggegevens van de camera in bij Instellingen.");
                return;
            }

            var progress = new Progress<DownloadStatus>(status =>
            {
                if (_fetch == source)
                {
                    ShowHint(status.State == DownloadState.Unreachable
                        ? "De camera slaapt of is niet bereikbaar.\nMaak hem wakker met het livebeeld in de app van de camera, dan haalt birdy deze opname op."
                        : status.Percent == 0 ? "Ophalen van de camera…" : $"Ophalen van de camera… {status.Percent}%");
                }
            });

            // On another thread, because the library reads and writes files without async.
            var saved = await Task.Run(() => downloader.DownloadAsync(item.Recording, progress, source.Token));
            item.Path = saved.Path;
            DeleteButton.IsEnabled = SelectedFiles.Count > 0;

            if (_fetch == source)
            {
                _fetch = null; // A late report must not cover the recording.
                ShowFile(item.Recording.Media, item.Path!);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            if (_fetch == source)
            {
                _fetch = null;
                ShowHint(Describe(exception));
            }
        }
        finally
        {
            if (_fetch == source)
            {
                _fetch = null;
            }
        }
    }

    /// <summary>Fetches a recording from the server into the cache and shows it; asks the server to download it when it does not have it yet.</summary>
    private async Task FetchFromServerAsync(ServerBackend server, RecordingItem item, CancellationTokenSource source)
    {
        try
        {
            var path = await server.FetchToCacheAsync(item.Recording, source.Token);

            if (path is null)
            {
                var started = await server.RequestDownloadAsync(item.Recording.FileName, source.Token);

                if (_fetch == source)
                {
                    _fetch = null;
                    ShowHint(started
                        ? "De server haalt deze opname op van de camera. Hij verschijnt zodra dat klaar is."
                        : "De camera slaapt. Maak hem wakker met de iCSee-app; de server haalt de opname dan op.");
                }

                return;
            }

            item.Path = path;
            DeleteButton.IsEnabled = SelectedFiles.Count > 0;

            if (_fetch == source)
            {
                _fetch = null;
                ShowFile(item.Recording.Media, path);
            }
        }
        catch (Exception exception) when (IsServerError(exception))
        {
            if (_fetch == source)
            {
                _fetch = null;
                ShowHint($"De server is niet bereikbaar: {exception.Message}");
            }
        }
    }

    private static bool IsServerError(Exception exception) =>
        exception is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException
            or UriFormatException or ArgumentException;

    private void ShowHint(string text)
    {
        VideoPanel.Stop();
        PhotoImage.Source = null;
        HintText.Text = text;
        VideoPanel.Visibility = Visibility.Hidden;
        PhotoImage.Visibility = Visibility.Collapsed;
        HintText.Visibility = Visibility.Visible;
    }

    private void ShowFile(MediaType media, string path)
    {
        if (media == MediaType.Video)
        {
            VideoPanel.Play(path);
            VideoPanel.Visibility = Visibility.Visible;
        }
        else if (ShowPhoto(path))
        {
            PhotoImage.Visibility = Visibility.Visible;
        }
        else
        {
            return;
        }

        HintText.Visibility = Visibility.Collapsed;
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
            ShowHint($"De foto is niet te openen: {exception.Message}");

            return false;
        }
    }

    private void SetRefreshing(bool isRefreshing)
    {
        RefreshButton.Visibility = isRefreshing ? Visibility.Collapsed : Visibility.Visible;
        StopButton.Visibility = isRefreshing ? Visibility.Visible : Visibility.Collapsed;
        StopButton.IsEnabled = isRefreshing;
        SettingsButton.IsEnabled = !isRefreshing;
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private static string Describe(Exception exception) => exception switch
    {
        CameraLoginException => "De camera weigert de inlognaam of het wachtwoord. Controleer ze bij Instellingen.",
        CameraException => $"De camera gaf een fout. {exception.Message}",
        DiskFullException => "Er is minder dan 5 GB vrij op de schijf.",
        _ => $"Opslaan lukt niet. {exception.Message}",
    };

    private static bool IsExpected(Exception exception) =>
        exception is CameraException or DiskFullException || IsStorageError(exception);

    private static bool IsStorageError(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or SqliteException or ArgumentException or NotSupportedException;
}
