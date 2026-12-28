using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LibVLCSharp.Shared;

namespace birdy;

/// <summary>Plays a video with VLC, because Windows cannot play H.265 without an extra codec.</summary>
public partial class VideoPanel : UserControl
{
    private readonly DispatcherTimer _timer;
    private LibVLC? _vlc;
    private MediaPlayer? _player;
    private Task _commands = Task.CompletedTask;
    private bool _isUpdatingSlider;

    public VideoPanel()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => ShowTime(), Dispatcher);
        _timer.Stop();
    }

    public void Play(string path)
    {
        if (_player is null)
        {
            _vlc = new LibVLC();
            _player = new MediaPlayer(_vlc);
            VideoView.MediaPlayer = _player;
        }

        var vlc = _vlc!;
        Run(player =>
        {
            using var media = new Media(vlc, new Uri(path));
            player.Play(media);
        });
        _timer.Start();
    }

    public void Stop()
    {
        _timer.Stop();
        Run(player => player.Stop());
    }

    public void Shutdown()
    {
        _timer.Stop();
        VideoView.MediaPlayer = null;
        Run(player =>
        {
            player.Stop();
            player.Dispose();
            _vlc?.Dispose();
        });
        _player = null;
    }

    /// <summary>
    /// Runs a command on another thread, one at a time and in order. VLC can wait for the window to answer,
    /// so a call on the thread of the window could wait forever.
    /// </summary>
    private void Run(Action<MediaPlayer> command)
    {
        if (_player is { } player)
        {
            _commands = _commands.ContinueWith(_ => command(player), TaskScheduler.Default);
        }
    }

    private void PlayButton_Click(object sender, RoutedEventArgs e) =>
        Run(player =>
        {
            switch (player.State)
            {
                case VLCState.Ended or VLCState.Stopped or VLCState.Error:
                    player.Stop();
                    player.Play();
                    break;
                case VLCState.Paused:
                    player.SetPause(false);
                    break;
                default:
                    player.SetPause(true);
                    break;
            }
        });

    private void TimeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUpdatingSlider)
        {
            var position = (float)e.NewValue;
            Run(player => player.Position = position);
        }
    }

    private void ShowTime()
    {
        if (_player is not { } player)
        {
            return;
        }

        var state = player.State;
        var hasEnded = state == VLCState.Ended;
        var length = Math.Max(player.Length, 0);
        PlayButton.Content = hasEnded ? "Opnieuw" : state == VLCState.Paused ? "Afspelen" : "Pauze";
        TimeText.Text = state == VLCState.Error
            ? "Niet af te spelen"
            : $"{Format(hasEnded ? length : Math.Max(player.Time, 0))} / {Format(length)}";
        TimeSlider.IsEnabled = !hasEnded;

        // Leave the slider alone while the user drags it.
        if (!TimeSlider.IsMouseCaptureWithin)
        {
            _isUpdatingSlider = true;
            TimeSlider.Value = hasEnded ? 1 : Math.Max(player.Position, 0);
            _isUpdatingSlider = false;
        }
    }

    private static string Format(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds).ToString(@"m\:ss");
}
