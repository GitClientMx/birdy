using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using birdy.Core;
using LibVLCSharp.Shared;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using MediaType = birdy.Core.MediaType;

namespace birdy;

/// <summary>Makes the small images for the lists, one at a time. Use it from the thread of the window.</summary>
public sealed class ThumbnailLoader(RecordingLibrary library) : IDisposable
{
    // Twice the width in the list, so it stays sharp on a screen with a high resolution.
    private const int Width = 184;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // The last request comes first: that row is in view, while earlier ones may have scrolled away.
    private readonly Stack<RecordingItem> _waiting = [];
    private readonly SemaphoreSlim _files = new(1);
    private LibVLC? _vlc;
    private bool _isRunning;
    private bool _isDisposed;

    public void Request(RecordingItem item)
    {
        _waiting.Push(item);

        if (!_isRunning)
        {
            _ = RunAsync();
        }
    }

    /// <summary>Waits until no recording is open, and opens none until the result is disposed.</summary>
    public async Task<IDisposable> PauseAsync()
    {
        await _files.WaitAsync();

        return new Pause(_files);
    }

    public void Dispose()
    {
        _isDisposed = true;
        _waiting.Clear();

        if (!_isRunning)
        {
            _vlc?.Dispose();
        }
    }

    private async Task RunAsync()
    {
        _isRunning = true;
        await Task.Yield(); // The list is still being drawn when it asks for an image.

        while (_waiting.TryPop(out var item))
        {
            await _files.WaitAsync();

            try
            {
                if (item.Path is { } path && await Task.Run(() => Load(item.Recording, path)) is { } image && item.Path == path)
                {
                    item.Thumbnail = image;
                }
            }
            finally
            {
                _files.Release();
            }
        }

        _isRunning = false;

        if (_isDisposed)
        {
            _vlc?.Dispose();
        }
    }

    // Without an image the list still works, so a file that cannot be read is not an error here.
    private BitmapSource? Load(Recording recording, string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            if (recording.Media == MediaType.Photo)
            {
                return ReadImage(path);
            }

            var thumbnail = library.ThumbnailPath(recording);

            if (!File.Exists(thumbnail))
            {
                if (CaptureFrame(path, (recording.EndTime - recording.BeginTime) / 3) is not { } frame)
                {
                    return null;
                }

                WriteImage(thumbnail, frame);
            }

            return ReadImage(thumbnail);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException
            or FileFormatException or VLCException)
        {
            return null;
        }
    }

    private static BitmapImage ReadImage(string path)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad; // Do not keep the file open.
        image.DecodePixelWidth = Width;
        image.UriSource = new Uri(path);
        image.EndInit();
        image.Freeze();

        return image;
    }

    private static void WriteImage(string path, BitmapSource image)
    {
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(image));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using (var stream = File.Create(path + ".part"))
        {
            encoder.Save(stream);
        }

        File.Move(path + ".part", path, overwrite: true);
    }

    /// <summary>Lets VLC draw in memory instead of in a window, and keeps the first image after the start time.</summary>
    private BitmapSource? CaptureFrame(string path, TimeSpan start)
    {
        _vlc ??= new LibVLC("--no-audio", "--avcodec-hw=none");
        var frame = new TaskCompletionSource<BitmapSource?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffer = IntPtr.Zero;
        int width = 0, height = 0;

        uint Format(ref IntPtr opaque, IntPtr chroma, ref uint videoWidth, ref uint videoHeight, ref uint pitch, ref uint lines)
        {
            height = Math.Max(1, (int)(videoHeight * Width / videoWidth));
            width = Width;
            Marshal.Copy("RV32"u8.ToArray(), 0, chroma, 4);
            (videoWidth, videoHeight, pitch, lines) = ((uint)width, (uint)height, (uint)width * 4, (uint)height);
            buffer = Marshal.AllocHGlobal(width * 4 * height);

            return 1;
        }

        void Cleanup(ref IntPtr opaque)
        {
        }

        IntPtr Lock(IntPtr opaque, IntPtr planes)
        {
            Marshal.WriteIntPtr(planes, buffer);

            return IntPtr.Zero;
        }

        void Display(IntPtr opaque, IntPtr picture)
        {
            if (!frame.Task.IsCompleted)
            {
                var image = BitmapSource.Create(
                    width, height, 96, 96, PixelFormats.Bgr32, null, buffer, width * 4 * height, width * 4);
                image.Freeze();
                frame.TrySetResult(image);
            }
        }

        // VLC keeps only pointers to these, so they need a reference here until the player is gone.
        MediaPlayer.LibVLCVideoFormatCb format = Format;
        MediaPlayer.LibVLCVideoCleanupCb cleanup = Cleanup;
        MediaPlayer.LibVLCVideoLockCb lockBuffer = Lock;
        MediaPlayer.LibVLCVideoDisplayCb display = Display;

        try
        {
            using var player = new MediaPlayer(_vlc);
            using var media = new Media(_vlc, new Uri(path));
            media.AddOption(FormattableString.Invariant($":start-time={start.TotalSeconds:0.0}"));
            player.EndReached += (_, _) => frame.TrySetResult(null);
            player.EncounteredError += (_, _) => frame.TrySetResult(null);
            player.SetVideoFormatCallbacks(format, cleanup);
            player.SetVideoCallbacks(lockBuffer, null, display);
            player.Play(media);
            var isReady = frame.Task.Wait(Timeout);
            player.Stop();

            return isReady ? frame.Task.Result : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            GC.KeepAlive(format);
            GC.KeepAlive(cleanup);
            GC.KeepAlive(lockBuffer);
            GC.KeepAlive(display);
        }
    }

    private sealed class Pause(SemaphoreSlim files) : IDisposable
    {
        public void Dispose() => files.Release();
    }
}
