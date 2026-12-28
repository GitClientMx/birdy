namespace birdy.Core;

public enum DownloadState
{
    Listing,
    Downloading,

    /// <summary>Everything is downloaded; the next check comes after a pause.</summary>
    UpToDate,

    /// <summary>The camera sleeps or dropped the connection.</summary>
    Unreachable,

    /// <summary>The camera answered with an error; the next try comes after a pause.</summary>
    Failed,
}

/// <summary>Saved is the recording that was just downloaded, if any.</summary>
public sealed record DownloadStatus(
    DownloadState State, int Completed = 0, int Total = 0, StoredRecording? Saved = null, Exception? Error = null);

public sealed class DownloaderOptions
{
    /// <summary>How long to wait before trying an unreachable camera again.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to leave the camera alone after a round, so it can go to sleep.</summary>
    public TimeSpan PauseAfterRound { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How far back the first list goes.</summary>
    public int HistoryInMonths { get; init; } = 24;

    /// <summary>Space in bytes that has to stay free on the disk.</summary>
    public long ReservedSpace { get; init; } = 5_000_000_000;
}

public sealed class DiskFullException() : Exception("There is not enough free space on the disk.");

/// <summary>Copies new recordings from the camera to the library, and waits when the camera sleeps.</summary>
public sealed class Downloader(
    Camera camera, RecordingLibrary library, DownloaderOptions? options = null, TimeProvider? timeProvider = null)
{
    private const int MaxFailuresInARow = 5;

    // A long recording can begin before a short one and end after it, so look back further than the latest known one.
    private static readonly TimeSpan Overlap = TimeSpan.FromDays(1);

    // A recording that ended this recently may still be growing.
    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(1);

    private readonly DownloaderOptions _options = options ?? new DownloaderOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private bool _hasFullList;

    /// <summary>
    /// Keeps downloading until it is cancelled. Stops with an exception when waiting does not help:
    /// a refused login (more tries could lock the account), a full disk or a folder that cannot be written.
    /// </summary>
    public async Task RunAsync(IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            var wait = _options.PauseAfterRound;

            try
            {
                await RunOnceAsync(progress, cancellationToken);
            }
            catch (CameraUnreachableException exception)
            {
                progress?.Report(new DownloadStatus(DownloadState.Unreachable, Error: exception));
                wait = _options.RetryInterval;
            }
            catch (CameraException exception) when (exception is not CameraLoginException)
            {
                progress?.Report(new DownloadStatus(DownloadState.Failed, Error: exception));
            }

            await Task.Delay(wait, cancellationToken);
        }
    }

    /// <summary>Asks for new recordings and downloads everything that is missing.</summary>
    public async Task RunOnceAsync(IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report(new DownloadStatus(DownloadState.Listing));
        await UpdateListAsync(cancellationToken);

        var pending = library.GetPending();
        var completed = 0;
        var failuresInARow = 0;

        foreach (var recording in pending)
        {
            progress?.Report(new DownloadStatus(DownloadState.Downloading, completed, pending.Count));

            if (library.FreeSpace < _options.ReservedSpace + recording.SizeInKilobytes * 1024L)
            {
                throw new DiskFullException();
            }

            try
            {
                var saved = library.Save(recording, await camera.DownloadAsync(recording, cancellationToken));
                completed++;
                failuresInARow = 0;
                progress?.Report(new DownloadStatus(DownloadState.Downloading, completed, pending.Count, saved));
            }
            catch (CameraUnreachableException)
            {
                library.MarkFailed(recording, isRefusal: false);
                throw;
            }
            catch (CameraException exception) when (exception is not CameraLoginException)
            {
                library.MarkFailed(recording, isRefusal: true);

                if (++failuresInARow == MaxFailuresInARow)
                {
                    throw;
                }
            }
        }

        progress?.Report(new DownloadStatus(DownloadState.UpToDate, completed, pending.Count));
    }

    private async Task UpdateListAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetLocalNow().DateTime;

        foreach (var media in new[] { MediaType.Photo, MediaType.Video })
        {
            // The first round lists everything. The camera cannot tell an empty month from an error,
            // so a month that was missed once is found again the next time birdy starts.
            var from = _hasFullList && library.LatestBeginTime(media) is { } latest
                ? latest - Overlap
                : new DateTime(now.Year, now.Month, 1).AddMonths(1 - _options.HistoryInMonths);

            // The clock of the camera may be ahead.
            var found = await camera.ListAsync(media, from, now + Overlap, cancellationToken);
            library.Add(found.Where(recording => recording.EndTime <= now - SettleTime));
        }

        _hasFullList = true;
    }
}
