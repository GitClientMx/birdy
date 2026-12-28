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

/// <summary>
/// Saved is the recording that was just downloaded, and Found are new recordings in the list.
/// Percent is how much of the current file is received.
/// </summary>
public sealed record DownloadStatus(
    DownloadState State,
    int Completed = 0,
    int Total = 0,
    StoredRecording? Saved = null,
    IReadOnlyList<Recording>? Found = null,
    int Percent = 0,
    Exception? Error = null);

public sealed class DownloaderOptions
{
    /// <summary>How long to wait before trying an unreachable camera again. Short, because a bird wakes it only briefly.</summary>
    public TimeSpan RetryInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to leave the camera alone after a round, so it can go to sleep. Ends as soon as it sleeps.</summary>
    public TimeSpan PauseAfterRound { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>The pause when the camera just woke up or has a recording that just ended, so birdy gets it before the camera sleeps.</summary>
    public TimeSpan SettlePause { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long to stay connected at most after the camera woke up, to wait for the video of the bird.</summary>
    public TimeSpan HoldTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>In onlyNew mode, how many days back missing recordings are still fetched on their own.</summary>
    public int BacklogDays { get; init; } = 7;

    /// <summary>In onlyNew mode, the most recordings to fetch in one wake, so the camera can sleep again soon.</summary>
    public int MaxDownloadsPerWake { get; init; } = 50;

    /// <summary>How far back the first list goes.</summary>
    public int HistoryInMonths { get; init; } = 24;

    /// <summary>Space in bytes that has to stay free on the disk.</summary>
    public long ReservedSpace { get; init; } = 5_000_000_000;
}

public sealed class DiskFullException() : Exception("There is not enough free space on the disk.");

/// <summary>
/// Copies recordings from the camera to the library, and waits when the camera sleeps.
/// The methods can be used at the same time; the camera gets one connection at a time,
/// and for a short while after it woke up one more that only keeps it awake.
/// </summary>
public sealed class Downloader(
    Camera camera, RecordingLibrary library, DownloaderOptions? options = null, TimeProvider? timeProvider = null)
{
    private const int MaxFailuresInARow = 5;

    // A long recording can begin before a short one and end after it, so look back further than the latest known one.
    private static readonly TimeSpan Overlap = TimeSpan.FromDays(1);

    // A recording that ended this recently may still be growing.
    private static readonly TimeSpan SettleTime = TimeSpan.FromMinutes(1);

    // Unless it stayed the same for this long: the camera can be asleep again before the minute is over.
    private static readonly TimeSpan StableTime = TimeSpan.FromSeconds(2);

    private readonly DownloaderOptions _options = options ?? new DownloaderOptions();
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _cameraGate = new(1);
    private readonly SemaphoreSlim _listGate = new(1);
    private readonly Dictionary<Recording, DateTime> _settling = [];
    private Queue<(MediaType Media, DateTime Month)>? _history;
    private DateTime _latestVideoEnd;

    /// <summary>Updates the list of recordings without downloading them. Waits until the camera is awake.</summary>
    public Task RefreshAsync(IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default)
    {
        // Not at every try: until the camera answers, the last report has to stay that it is unreachable.
        progress?.Report(new DownloadStatus(DownloadState.Listing));

        return RetryWhileUnreachableAsync(async () =>
        {
            await UpdateListAsync(withHistory: true, progress, cancellationToken);
            progress?.Report(new DownloadStatus(DownloadState.UpToDate));

            return true;
        }, progress, cancellationToken);
    }

    /// <summary>Downloads one recording. Waits until the camera is awake.</summary>
    public Task<StoredRecording> DownloadAsync(
        Recording recording, IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default)
    {
        progress?.Report(new DownloadStatus(DownloadState.Downloading, 0, 1));

        return RetryWhileUnreachableAsync(
            async () => (await FetchAsync(
                recording, progress is null ? null : new PercentProgress(recording, progress), cancellationToken))!,
            progress,
            cancellationToken);
    }

    /// <summary>
    /// Downloads one recording if the camera is awake now, without waiting for it.
    /// Throws <see cref="CameraUnreachableException"/> when the camera sleeps, so the caller can ask the user to wake it.
    /// </summary>
    public async Task<StoredRecording> DownloadNowAsync(
        Recording recording, IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default) =>
        (await FetchAsync(
            recording, progress is null ? null : new PercentProgress(recording, progress), cancellationToken))!;

    /// <summary>
    /// Keeps downloading until it is cancelled. Stops with an exception when waiting does not help:
    /// a refused login (more tries could lock the account), a full disk or a folder that cannot be written.
    /// For onlyNew, see <see cref="RunOnceAsync"/>.
    /// </summary>
    public async Task RunAsync(
        IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default, bool onlyNew = false)
    {
        var wasAsleep = false;
        DateTime? wokeAt = null;
        DvripSession? held = null;

        try
        {
            while (true)
            {
                TimeSpan? wait = null;

                try
                {
                    if (wasAsleep)
                    {
                        held = await camera.OpenSessionAsync(cancellationToken);
                        wokeAt = LocalNow;
                        wasAsleep = false;
                    }

                    if (held is not null)
                    {
                        await held.KeepAliveAsync(cancellationToken);
                    }

                    var isSettling = await RunOnceAsync(progress, cancellationToken, onlyNew);

                    // The video of the bird that woke the camera is not in the list until the bird is gone.
                    var isHolding = LocalNow - wokeAt < _options.HoldTime && _latestVideoEnd < wokeAt;

                    if (isSettling || isHolding)
                    {
                        wait = _options.SettlePause;
                    }

                    if (!isHolding)
                    {
                        held?.Dispose();
                        held = null;
                    }
                }
                catch (CameraUnreachableException exception)
                {
                    progress?.Report(new DownloadStatus(DownloadState.Unreachable, Error: exception));
                    held?.Dispose();
                    held = null;
                    wasAsleep = true;
                    wait = _options.RetryInterval;
                }
                catch (CameraException exception) when (exception is not CameraLoginException)
                {
                    progress?.Report(new DownloadStatus(DownloadState.Failed, Error: exception));
                    held?.Dispose();
                    held = null;
                }

                if (wait is { } delay)
                {
                    await Task.Delay(delay, cancellationToken);
                }
                else
                {
                    wasAsleep = await SleepsWithinPauseAsync(cancellationToken);
                }
            }
        }
        finally
        {
            held?.Dispose();
        }
    }

    private DateTime LocalNow => _timeProvider.GetLocalNow().DateTime;

    /// <summary>Waits for the pause after a round, or shorter when the camera falls asleep: the next bird can come at any time.</summary>
    private async Task<bool> SleepsWithinPauseAsync(CancellationToken cancellationToken)
    {
        var pause = Task.Delay(_options.PauseAfterRound, cancellationToken);

        while (await Task.WhenAny(pause, Task.Delay(_options.RetryInterval, cancellationToken)) != pause)
        {
            if (!await camera.IsAwakeAsync(cancellationToken))
            {
                return true;
            }
        }

        await pause;

        return false;
    }

    /// <summary>
    /// Asks for new recordings and downloads everything that is missing, or with onlyNew
    /// what moved in the last few days, newest first and at most a set number per wake.
    /// Returns whether a video of movement is not complete yet, so it may follow soon.
    /// </summary>
    public async Task<bool> RunOnceAsync(
        IProgress<DownloadStatus>? progress = null, CancellationToken cancellationToken = default, bool onlyNew = false)
    {
        progress?.Report(new DownloadStatus(DownloadState.Listing));
        var isSettling = await UpdateListAsync(withHistory: !onlyNew, progress, cancellationToken);

        var pending = library.GetPending();

        if (onlyNew)
        {
            // Catch up the last few days after the computer was off, but not so many at once that the camera cannot sleep.
            pending = pending.Where(WantsNow).Take(_options.MaxDownloadsPerWake).ToList();
        }
        var completed = 0;
        var failuresInARow = 0;

        foreach (var recording in pending)
        {
            progress?.Report(new DownloadStatus(DownloadState.Downloading, completed, pending.Count));

            try
            {
                var saved = await FetchAsync(recording, null, cancellationToken, onlyIfPending: true);
                completed++;
                failuresInARow = 0;
                progress?.Report(new DownloadStatus(DownloadState.Downloading, completed, pending.Count, saved));
            }
            catch (CameraException exception) when (exception is not (CameraUnreachableException or CameraLoginException))
            {
                if (++failuresInARow == MaxFailuresInARow)
                {
                    throw;
                }
            }
        }

        progress?.Report(new DownloadStatus(DownloadState.UpToDate, completed, pending.Count));

        return isSettling;
    }

    private DateTime StartOfYesterday => _timeProvider.GetLocalNow().Date.AddDays(-1);

    private bool WantsNow(Recording recording) =>
        recording.Trigger != RecordingTrigger.LiveView
        && recording.BeginTime >= LocalNow.Date.AddDays(-_options.BacklogDays);

    private async Task<T> RetryWhileUnreachableAsync<T>(
        Func<Task<T>> action, IProgress<DownloadStatus>? progress, CancellationToken cancellationToken)
    {
        while (true)
        {
            try
            {
                return await action();
            }
            catch (CameraUnreachableException exception)
            {
                progress?.Report(new DownloadStatus(DownloadState.Unreachable, Error: exception));
            }

            await Task.Delay(_options.RetryInterval, cancellationToken);
        }
    }

    /// <summary>With onlyIfPending the result is null when the recording was downloaded, hidden or removed meanwhile.</summary>
    private async Task<StoredRecording?> FetchAsync(
        Recording recording, IProgress<long>? progress, CancellationToken cancellationToken, bool onlyIfPending = false)
    {
        if (library.FreeSpace < _options.ReservedSpace + recording.SizeInKilobytes * 1024L)
        {
            throw new DiskFullException();
        }

        await _cameraGate.WaitAsync(cancellationToken);

        try
        {
            if (onlyIfPending && library.GetPending().All(pending => pending.FileName != recording.FileName))
            {
                return null;
            }

            return library.Save(recording, await camera.DownloadAsync(recording, progress, cancellationToken));
        }
        catch (CameraException exception) when (exception is not CameraLoginException)
        {
            library.MarkFailed(recording, isRefusal: exception is not CameraUnreachableException);
            throw;
        }
        finally
        {
            _cameraGate.Release();
        }
    }

    /// <summary>
    /// Asks for the recordings since the latest known one, and once per run also for all earlier months. The camera
    /// cannot tell an empty month from an error, so this way a month that was missed is found the next time.
    /// Returns whether a video of movement is still growing or has to follow a photo.
    /// </summary>
    private async Task<bool> UpdateListAsync(
        bool withHistory, IProgress<DownloadStatus>? progress, CancellationToken cancellationToken)
    {
        var isSettling = false;
        var latestPhotoEnd = DateTime.MinValue;
        await _listGate.WaitAsync(cancellationToken);

        try
        {
            var now = _timeProvider.GetLocalNow().DateTime;

            foreach (var media in new[] { MediaType.Photo, MediaType.Video })
            {
                var from = library.LatestBeginTime(media) - Overlap;

                // Without the history the list always has to cover today and yesterday.
                if (!withHistory && !(from < StartOfYesterday))
                {
                    from = StartOfYesterday;
                }

                if (from is { } begin)
                {
                    // The clock of the camera may be ahead.
                    await ListAsync(media, begin, now + Overlap);
                }
            }

            if (!withHistory)
            {
                return isSettling;
            }

            _history ??= new(
                from monthsAgo in Enumerable.Range(0, _options.HistoryInMonths)
                from media in new[] { MediaType.Photo, MediaType.Video }
                select (media, new DateTime(now.Year, now.Month, 1).AddMonths(-monthsAgo)));

            // A month leaves the queue when it is stored, so after an interruption the rest follows.
            while (_history.TryPeek(out var item))
            {
                var end = item.Month.AddMonths(1).AddSeconds(-1);
                await ListAsync(item.Media, item.Month, end > now ? now + Overlap : end);
                _history.Dequeue();
            }

            return isSettling;

            async Task ListAsync(MediaType media, DateTime from, DateTime to)
            {
                await _cameraGate.WaitAsync(cancellationToken);
                IReadOnlyList<Recording> found;

                try
                {
                    found = await camera.ListAsync(media, from, to, cancellationToken);
                }
                finally
                {
                    _cameraGate.Release();
                }

                var complete = found.Where(IsComplete).ToList();

                if (media == MediaType.Video)
                {
                    _latestVideoEnd = complete.Where(recording => recording.Trigger == RecordingTrigger.Motion)
                        .Select(recording => recording.EndTime).Append(_latestVideoEnd).Max();

                    // The photo was listed first, and its video follows.
                    isSettling = isSettling && _latestVideoEnd < latestPhotoEnd;
                }

                // Not when the clock of the camera is far ahead: then birdy would keep it awake.
                var recent = (media == MediaType.Photo ? found : found.Except(complete))
                    .Where(recording => recording.Trigger == RecordingTrigger.Motion
                        && recording.EndTime > now - SettleTime && recording.EndTime <= now + SettleTime)
                    .ToList();

                if (recent.Count > 0)
                {
                    isSettling = true;

                    if (media == MediaType.Photo)
                    {
                        latestPhotoEnd = recent.Max(recording => recording.EndTime);
                    }
                }

                var added = library.Add(complete);
                progress?.Report(new DownloadStatus(DownloadState.Listing, Found: added.Count > 0 ? added : null));
            }

            // A recording that grew has another end or size, so it is another key.
            bool IsComplete(Recording recording)
            {
                // A photo does not grow, and after a bird there is often only time for the photo.
                if (recording.Media == MediaType.Photo || recording.EndTime <= now - SettleTime)
                {
                    _settling.Remove(recording);
                    return true;
                }

                _settling.TryAdd(recording, now);

                return now - _settling[recording] >= StableTime;
            }
        }
        finally
        {
            _listGate.Release();
        }
    }

    /// <summary>Reports whole percents only, because a file arrives in thousands of pieces.</summary>
    private sealed class PercentProgress(Recording recording, IProgress<DownloadStatus> progress) : IProgress<long>
    {
        private int _last;

        public void Report(long received)
        {
            var percent = (int)Math.Min(100, received * 100 / Math.Max(1, recording.SizeInKilobytes * 1024L));

            if (percent != _last)
            {
                _last = percent;
                progress.Report(new DownloadStatus(DownloadState.Downloading, 0, 1, Percent: percent));
            }
        }
    }
}
