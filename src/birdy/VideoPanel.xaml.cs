using System.Windows;
using System.Windows.Automation;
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
    private bool _isWaitingForLive;
    private bool _isLive;

    public VideoPanel()
    {
        InitializeComponent();
        _timer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(200), DispatcherPriority.Background, (_, _) => ShowTime(), Dispatcher);
        _timer.Stop();
    }

    /// <summary>The first image of the live view is there.</summary>
    public event EventHandler? LiveStarted;

    /// <summary>The live view did not start, or the camera stopped sending.</summary>
    public event EventHandler? LiveEnded;

    public void Play(string path) => Play(new Uri(path), isLive: false);

    public void PlayLive(Uri address) => Play(address, isLive: true);

    private void Play(Uri address, bool isLive)
    {
        if (_player is null)
        {
            // The camera can take longer than the usual 5 seconds to start the live view.
            _vlc = new LibVLC("--ipv4-timeout=20000");
            _player = new MediaPlayer(_vlc);
            VideoView.MediaPlayer = _player;
        }

        _isLive = _isWaitingForLive = isLive;
        Controls.Visibility = isLive ? Visibility.Collapsed : Visibility.Visible;
        var vlc = _vlc!;
        Run(player =>
        {
            using var media = new Media(vlc, address);

            if (isLive)
            {
                media.AddOption(":rtsp-tcp");
                media.AddOption(":network-caching=1500");
            }

            player.Play(media);
        });
        _timer.Start();
    }

    /// <summary>The task ends when the player has let go of the file.</summary>
    public Task Stop()
    {
        _timer.Stop();
        Run(player => player.Stop());

        return _commands;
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

        if (_isLive)
        {
            // Commands run one after another, so until this one is done the state is that of the previous video.
            if (_commands.IsCompleted)
            {
                CheckLive(player, state);
            }

            return;
        }

        var hasEnded = state == VLCState.Ended;
        var length = Math.Max(player.Length, 0);
        var action = hasEnded ? "Opnieuw" : state == VLCState.Paused ? "Afspelen" : "Pauze";
        PlayButton.Tag = FindResource(action == "Pauze" ? "PauseIcon" : "PlayIcon");
        PlayButton.ToolTip = action;
        AutomationProperties.SetName(PlayButton, action);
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

    private void CheckLive(MediaPlayer player, VLCState state)
    {
        if (state is VLCState.Ended or VLCState.Error)
        {
            _timer.Stop();
            LiveEnded?.Invoke(this, EventArgs.Empty);
        }
        else if (_isWaitingForLive && player.VoutCount > 0)
        {
            _isWaitingForLive = false;
            LiveStarted?.Invoke(this, EventArgs.Empty);
        }
    }

    private static string Format(long milliseconds) => TimeSpan.FromMilliseconds(milliseconds).ToString(@"m\:ss");
}
