using System.Diagnostics;
using birdy.Core;

namespace birdy.Server;

/// <summary>
/// Gives a small image for a recording: the photo itself, or a frame from a video made with ffmpeg and kept
/// next to the video so it is made only once. Returns null when there is no image, instead of failing.
/// </summary>
public sealed class ThumbnailMaker(RecordingLibrary library, string ffmpeg)
{
    // The same width the app asks for in its lists.
    private const int Width = 184;

    // One at a time, so a busy list does not start many ffmpeg processes at once.
    private readonly SemaphoreSlim _gate = new(1);

    public async Task<string?> GetAsync(string fileName, CancellationToken cancellationToken = default)
    {
        if (library.Find(fileName) is not { Path: { } path } stored || !File.Exists(path))
        {
            return null;
        }

        if (stored.Recording.Media == MediaType.Photo)
        {
            return path;
        }

        var thumbnail = library.ThumbnailPath(stored.Recording);

        if (File.Exists(thumbnail))
        {
            return thumbnail;
        }

        await _gate.WaitAsync(cancellationToken);

        try
        {
            if (File.Exists(thumbnail))
            {
                return thumbnail;
            }

            var seconds = (stored.Recording.EndTime - stored.Recording.BeginTime).TotalSeconds / 3;

            return await MakeAsync(path, thumbnail, seconds, cancellationToken) ? thumbnail : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<bool> MakeAsync(string video, string thumbnail, double seconds, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(thumbnail)!);
        var temporary = thumbnail + ".part";

        var start = new ProcessStartInfo(ffmpeg)
        {
            ArgumentList =
            {
                "-nostdin", "-y",
                "-ss", seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                "-i", video,
                "-an",
                "-frames:v", "1",
                "-vf", $"scale={Width}:-2",
                // Force the image format: the temporary name ends in .part, so ffmpeg cannot guess it.
                "-f", "mjpeg",
                temporary,
            },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };

        try
        {
            using var process = Process.Start(start);

            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync(cancellationToken);

            if (process.ExitCode == 0 && File.Exists(temporary))
            {
                File.Move(temporary, thumbnail, overwrite: true);

                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception)
        {
            // ffmpeg is missing or the frame could not be written; the list works without the image.
        }

        if (File.Exists(temporary))
        {
            File.Delete(temporary);
        }

        return false;
    }
}
