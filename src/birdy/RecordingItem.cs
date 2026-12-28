using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using birdy.Core;

namespace birdy;

/// <summary>A row in the list of videos or photos.</summary>
public sealed class RecordingItem(StoredRecording stored, Action<RecordingItem> requestThumbnail) : INotifyPropertyChanged
{
    private static readonly CultureInfo Dutch = CultureInfo.GetCultureInfo("nl-NL");

    private string? _path = stored.Path;
    private bool _isFavorite = stored.IsFavorite;
    private bool _isHidden = stored.IsHidden;
    private ImageSource? _thumbnail;
    private bool _hasRequestedThumbnail;

    public event PropertyChangedEventHandler? PropertyChanged;

    public Recording Recording => stored.Recording;
    public DateTime BeginTime => Recording.BeginTime;
    public DateOnly Date => DateOnly.FromDateTime(BeginTime);
    public string Day => Capitalize(BeginTime.ToString("dddd d MMMM yyyy", Dutch));
    public string Time => BeginTime.ToString("HH:mm:ss", Dutch);
    public string Title => $"{Day}, {Time}";
    public Visibility FavoriteVisibility => IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DownloadVisibility => Path is null ? Visibility.Visible : Visibility.Collapsed;
    public double Opacity => IsHidden ? 0.55 : 1;
    public string AccessibleName =>
        $"{Day} {Time} {Description}{(IsFavorite ? " favoriet" : "")}{(Path is null ? " nog niet opgehaald" : "")}";

    public string Description
    {
        get
        {
            var trigger = Recording.Trigger switch
            {
                RecordingTrigger.Motion => "Beweging",
                RecordingTrigger.LiveView => "Livebeeld",
                _ => "Opname",
            };

            return Recording.Media == MediaType.Photo
                ? trigger
                : $"{trigger} · {(Recording.EndTime - Recording.BeginTime).TotalSeconds:0} s";
        }
    }

    /// <summary>The file on this computer, or null when the recording is only on the camera.</summary>
    public string? Path
    {
        get => _path;
        set
        {
            _path = value;
            _thumbnail = null;
            _hasRequestedThumbnail = false;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            _isHidden = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    /// <summary>A small image, or null. The list asks for it when the row comes into view, and only then is it made.</summary>
    public ImageSource? Thumbnail
    {
        get
        {
            // In server mode a thumbnail exists before the file is on this computer, so do not wait for a path.
            if (!_hasRequestedThumbnail)
            {
                _hasRequestedThumbnail = true;
                requestThumbnail(this);
            }

            return _thumbnail;
        }
        set
        {
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    private static string Capitalize(string text) => char.ToUpper(text[0], Dutch) + text[1..];
}
