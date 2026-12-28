using System.ComponentModel;
using System.Globalization;
using birdy.Core;

namespace birdy;

/// <summary>A row in the list of videos or photos.</summary>
public sealed class RecordingItem(StoredRecording stored) : INotifyPropertyChanged
{
    private static readonly CultureInfo Dutch = CultureInfo.GetCultureInfo("nl-NL");

    private string? _path = stored.Path;
    private bool _isFavorite = stored.IsFavorite;

    public event PropertyChangedEventHandler? PropertyChanged;

    public bool IsHidden { get; set; } = stored.IsHidden;
    public Recording Recording => stored.Recording;
    public DateTime BeginTime => Recording.BeginTime;
    public string Day => BeginTime.ToString("dddd d MMMM yyyy", Dutch);
    public string Time => BeginTime.ToString("HH:mm:ss", Dutch);
    public string FavoriteMark => IsFavorite ? "★" : "";
    public double Opacity => Path is null ? 0.55 : 1;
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
}
