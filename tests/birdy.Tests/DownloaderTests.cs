using birdy.Core;
using Microsoft.Data.Sqlite;

namespace birdy.Tests;

public sealed class DownloaderTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0);
    private static readonly byte[] Photo = [0xFF, 0xD8, 0xFF, 1, 2, 0xFF, 0xD9];

    private static readonly byte[] Video =
    [
        0, 0, 1, 0xFC, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 1, 2, 3,
        0, 0, 1, 0xFA, 0, 0, 2, 0, 8, 9,
    ];

    private readonly TemporaryFolder _folder = new();
    private readonly FakeCamera _fake = new();
    private readonly RecordingLibrary _library;

    public DownloaderTests() => _library = new RecordingLibrary(_folder.Path);

    public void Dispose()
    {
        _fake.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public async Task StoresPhotosAndVideosOnceOnly()
    {
        var photo = AddFile("[M]", Now.AddHours(-2), Photo, MediaType.Photo);
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        var downloader = CreateDownloader();

        await downloader.RunOnceAsync();
        await downloader.RunOnceAsync();

        var storedPhoto = Assert.Single(Downloaded(MediaType.Photo));
        Assert.Equal(photo, storedPhoto.Recording);
        Assert.Equal(Photo, File.ReadAllBytes(storedPhoto.Path!));
        var storedVideo = Assert.Single(Downloaded(MediaType.Video));
        Assert.Equal(video, storedVideo.Recording);
        Assert.Equal(
            AviWriter.Write(MediaParser.ParseVideo(Video).Blocks, TimeSpan.FromSeconds(8)),
            File.ReadAllBytes(storedVideo.Path!));
        Assert.Equal(2, DownloadCount);
        Assert.Empty(_folder.Files("*.part"));
    }

    [Fact]
    public void OrdersPhotosThenMotionThenLiveViewAndFailuresLast()
    {
        var live = AddFile("[R]", Now.AddHours(-1), Video);
        var oldMotion = AddFile("[M]", Now.AddHours(-3), Video);
        var newMotion = AddFile("[M]", Now.AddHours(-2), Video);
        var photo = AddFile("[M]", Now.AddHours(-4), Photo, MediaType.Photo);
        var failed = AddFile("[M]", Now.AddHours(-1), Photo, MediaType.Photo);
        _library.Add([live, oldMotion, newMotion, photo, failed]);
        _library.MarkFailed(failed, isRefusal: true);

        Assert.Equal([photo, newMotion, oldMotion, live, failed], _library.GetPending());
    }

    [Fact]
    public async Task FindsALongRecordingThatEndsAfterALaterShortOne()
    {
        var live = AddFile("[R]", Now.AddMinutes(-20), Video, end: Now);
        var motion = AddFile("[M]", Now.AddMinutes(-10), Video);
        var time = new TestTime(Now);
        var downloader = CreateDownloader(time: time);

        await downloader.RunOnceAsync();
        Assert.Equal([motion], Downloaded(MediaType.Video).Select(item => item.Recording));

        time.Now = Now.AddMinutes(5);
        await downloader.RunOnceAsync();
        Assert.Equal([motion, live], Downloaded(MediaType.Video).Select(item => item.Recording));
    }

    [Fact]
    public async Task ContinuesAfterTheCameraSleptAndDroppedTheConnection()
    {
        AddFile("[M]", Now.AddHours(-1), Video);
        AddFile("[M]", Now.AddHours(-2), Video);
        _fake.IsAsleep = true;
        _fake.DownloadsToDrop = 1;
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var states = new List<DownloadState>();
        var progress = new SynchronousProgress(status =>
        {
            states.Add(status.State);

            if (status.State == DownloadState.Unreachable)
            {
                _fake.IsAsleep = false;
            }

            if (status.State == DownloadState.UpToDate)
            {
                source.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateDownloader().RunAsync(progress, source.Token));

        Assert.Equal(2, states.Count(state => state == DownloadState.Unreachable));
        Assert.Equal(DownloadState.UpToDate, states[^1]);
        Assert.Equal(2, Downloaded(MediaType.Video).Count());
    }

    [Fact]
    public async Task ReportsASleepingCameraAsUnreachable()
    {
        _fake.IsAsleep = true;

        await Assert.ThrowsAsync<CameraUnreachableException>(() => CreateDownloader().RunOnceAsync());
    }

    [Fact]
    public async Task GivesUpOnADamagedFileButDownloadsTheOthers()
    {
        AddFile("[M]", Now.AddHours(-1), [1, 2, 3]);
        var good = AddFile("[M]", Now.AddHours(-2), Video);
        var downloader = CreateDownloader();

        for (var i = 0; i < RecordingLibrary.MaxRefusals + 2; i++)
        {
            await downloader.RunOnceAsync();
        }

        Assert.Equal(good, Assert.Single(Downloaded(MediaType.Video)).Recording);
        Assert.Empty(_library.GetPending());
        Assert.Equal(1 + RecordingLibrary.MaxRefusals, DownloadCount);
    }

    [Fact]
    public async Task StopsTheRoundWhenManyFilesInARowFail()
    {
        for (var i = 1; i <= 8; i++)
        {
            AddFile("[M]", Now.AddHours(-i), [1, 2, 3]);
        }

        await Assert.ThrowsAsync<CameraProtocolException>(() => CreateDownloader().RunOnceAsync());

        Assert.Equal(5, DownloadCount);
    }

    [Fact]
    public async Task StopsWhenTheLoginIsRefused()
    {
        var downloader = new Downloader(new Camera(_fake.Options("wrong-password")), _library, FastOptions());

        await Assert.ThrowsAsync<CameraLoginException>(() => downloader.RunAsync());
    }

    [Fact]
    public async Task StopsWhenTheDiskIsFull()
    {
        AddFile("[M]", Now.AddHours(-1), Video);

        await Assert.ThrowsAsync<DiskFullException>(() => CreateDownloader(reservedSpace: long.MaxValue / 2).RunAsync());

        Assert.Equal(0, DownloadCount);
    }

    [Fact]
    public async Task RefreshListsNewestFirstWithoutDownloading()
    {
        var old = AddFile("[M]", Now.AddMonths(-2), Video);
        var recent = AddFile("[M]", Now.AddHours(-1), Video);
        var found = new List<Recording>();
        var progress = new SynchronousProgress(status => found.AddRange(status.Found ?? []));
        var downloader = CreateDownloader();

        await downloader.RefreshAsync(progress);
        await downloader.RefreshAsync(progress);

        Assert.Equal([recent, old], found);
        Assert.Equal([recent, old], _library.GetRecordings(MediaType.Video).Select(item => item.Recording));
        Assert.All(_library.GetRecordings(MediaType.Video), item => Assert.Null(item.Path));
        Assert.Equal(0, DownloadCount);
    }

    [Fact]
    public async Task RefreshContinuesWithTheMonthWhereTheCameraFellAsleep()
    {
        AddFile("[M]", Now.AddHours(-1), Video);
        AddFile("[M]", Now.AddMonths(-2), Video);
        var hasSlept = false;
        var loginsBeforeSleep = 0;
        var progress = new SynchronousProgress(status =>
        {
            if (status.Found is not null && !hasSlept)
            {
                hasSlept = true;
                loginsBeforeSleep = _fake.LoginCount;
                _fake.IsAsleep = true;
            }
            else if (status.State == DownloadState.Unreachable)
            {
                _fake.IsAsleep = false;
            }
        });

        await CreateDownloader().RefreshAsync(progress);

        Assert.Equal(2, _library.GetRecordings(MediaType.Video).Count);

        // 24 months of photos and videos, and once the recent videos after waking up.
        Assert.True(hasSlept);
        Assert.Equal(24 * 2 + 1, _fake.LoginCount);
        Assert.Equal(2, loginsBeforeSleep);
    }

    [Fact]
    public async Task DownloadsOneRecordingAndWaitsForTheCamera()
    {
        var wanted = AddFile("[M]", Now.AddHours(-2), Video);
        AddFile("[M]", Now.AddHours(-1), Video);
        var downloader = CreateDownloader();
        await downloader.RefreshAsync();
        _fake.IsAsleep = true;
        var progress = new SynchronousProgress(status =>
        {
            if (status.State == DownloadState.Unreachable)
            {
                _fake.IsAsleep = false;
            }
        });

        var saved = await downloader.DownloadAsync(wanted, progress);

        Assert.Equal(wanted, saved.Recording);
        Assert.Equal([saved], Downloaded(MediaType.Video));
        Assert.True(File.Exists(saved.Path));
    }

    [Fact]
    public async Task ReportsThePercentageOfADownload()
    {
        var video = AddFile("[M]", Now.AddHours(-1), [.. Video, .. Enumerable.Repeat((byte)0xFF, 4096 - Video.Length)], kilobytes: 4);
        var percents = new List<int>();

        await CreateDownloader().DownloadAsync(
            video, new SynchronousProgress(status => percents.Add(status.Percent)));

        // The fake camera sends pieces of 1000 bytes.
        Assert.Equal([0, 24, 48, 73, 97, 100], percents);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeepsReportingUnreachableUntilTheCameraAnswers(bool isRefresh)
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        _library.Add([video]);
        _fake.IsAsleep = true;
        var states = new List<DownloadState>();
        var progress = new SynchronousProgress(status =>
        {
            states.Add(status.State);
            _fake.IsAsleep = states.Count(state => state == DownloadState.Unreachable) < 3;
        });
        var downloader = CreateDownloader();

        await (isRefresh ? downloader.RefreshAsync(progress) : downloader.DownloadAsync(video, progress));

        Assert.Equal(Enumerable.Repeat(DownloadState.Unreachable, 3), states.Skip(1).Take(3));
        Assert.DoesNotContain(DownloadState.Unreachable, states.Skip(4));
        Assert.Equal(isRefresh ? DownloadState.Listing : DownloadState.Downloading, states[4]);
    }

    [Fact]
    public async Task CancellingADownloadLeavesTheCameraFreeForTheNext()
    {
        var first = AddFile("[M]", Now.AddHours(-2), Video);
        var second = AddFile("[M]", Now.AddHours(-1), Video);
        var downloader = CreateDownloader();
        await downloader.RefreshAsync();
        using var source = new CancellationTokenSource();
        _fake.IsAsleep = true;
        var cancelled = downloader.DownloadAsync(
            first, new SynchronousProgress(status => { if (status.Error is not null) { source.Cancel(); } }), source.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        _fake.IsAsleep = false;

        await downloader.DownloadAsync(second);

        Assert.Equal(second, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task ReportsEachSavedRecording()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        var saved = new List<StoredRecording>();

        await CreateDownloader().RunOnceAsync(new SynchronousProgress(status =>
        {
            if (status.Saved is not null)
            {
                saved.Add(status.Saved);
            }
        }));

        Assert.Equal(video, Assert.Single(saved).Recording);
        Assert.Equal(Downloaded(MediaType.Video), saved);
    }

    [Fact]
    public void RemovesTheThumbnailTogetherWithTheFile()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        var thumbnail = _library.ThumbnailPath(video);
        Directory.CreateDirectory(Path.GetDirectoryName(thumbnail)!);
        File.WriteAllText(thumbnail, "image");

        _library.MarkRemoved(video);
        _library.MarkRemoved(video);

        Assert.StartsWith(_folder.Path, thumbnail);
        Assert.False(File.Exists(thumbnail));
    }

    [Fact]
    public async Task DownloadsARemovedFileAgainAndKeepsTheFavorite()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        var downloader = CreateDownloader();
        var saved = await downloader.DownloadAsync(await ListOneAsync(downloader));
        _library.SetFavorite(video, true);
        File.Delete(saved.Path!);

        _library.MarkRemoved(video);

        Assert.Equal(new StoredRecording(video, Path: null, IsFavorite: true), Assert.Single(_library.GetRecordings(MediaType.Video)));
        await downloader.DownloadAsync(video);
        Assert.True(File.Exists(Assert.Single(Downloaded(MediaType.Video)).Path));

        async Task<Recording> ListOneAsync(Downloader source)
        {
            await source.RefreshAsync();

            return Assert.Single(_library.GetRecordings(MediaType.Video)).Recording;
        }
    }

    [Fact]
    public async Task DownloadsOnlyNewMotionWhenAsked()
    {
        var today = AddFile("[M]", Now.AddHours(-1), Video);
        var yesterday = AddFile("[M]", Now.Date.AddDays(-1), Video);
        var photo = AddFile("[M]", Now.AddHours(-2), Photo, MediaType.Photo);
        AddFile("[R]", Now.AddHours(-3), Video);
        AddFile("[M]", Now.Date.AddDays(-1).AddSeconds(-1), Video);
        AddFile("[M]", Now.AddDays(-20), Video);

        await CreateDownloader().RunOnceAsync(onlyNew: true);

        Assert.Equal([today, yesterday], Downloaded(MediaType.Video).Select(item => item.Recording));
        Assert.Equal(photo, Assert.Single(Downloaded(MediaType.Photo)).Recording);

        // Two lists and three downloads: the camera is not awake for long, so no history.
        Assert.Equal(5, _fake.LoginCount);
    }

    [Fact]
    public async Task DownloadsEverythingWithTheSameDownloaderAfterOnlyNew()
    {
        AddFile("[M]", Now.AddHours(-1), Video);
        AddFile("[R]", Now.AddHours(-3), Video);
        AddFile("[M]", Now.AddDays(-20), Video);
        var downloader = CreateDownloader();

        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Single(Downloaded(MediaType.Video));

        await downloader.RunOnceAsync();
        Assert.Equal(3, Downloaded(MediaType.Video).Count());
    }

    [Fact]
    public async Task DownloadsWhatWasRecordedWhileTheComputerWasOff()
    {
        var known = AddFile("[M]", Now.AddDays(-6), Video);
        var missed = AddFile("[M]", Now.AddDays(-4), Video);
        _library.Add([known]);

        await CreateDownloader().RunOnceAsync(onlyNew: true);

        Assert.Equal([missed, known], _library.GetRecordings(MediaType.Video).Select(item => item.Recording));
        Assert.Equal([missed, known], Downloaded(MediaType.Video).Select(item => item.Recording));
    }

    [Fact]
    public async Task LeavesRecordingsOlderThanTheBacklogForAClick()
    {
        var recent = AddFile("[M]", Now.AddDays(-3), Video);
        var old = AddFile("[M]", Now.AddDays(-20), Video);
        _library.Add([recent, old]);

        await CreateDownloader().RunOnceAsync(onlyNew: true);

        Assert.Equal([recent, old], _library.GetRecordings(MediaType.Video).Select(item => item.Recording));
        Assert.Equal(recent, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task DownloadsAtMostTheWakeLimitAndGetsTheRestNextWake()
    {
        var newest = AddFile("[M]", Now.AddHours(-1), Video);
        var middle = AddFile("[M]", Now.AddHours(-2), Video);
        var oldest = AddFile("[M]", Now.AddHours(-3), Video);
        var options = new DownloaderOptions { ReservedSpace = 0, MaxDownloadsPerWake = 2 };
        var downloader = new Downloader(new Camera(_fake.Options()), _library, options, new TestTime(Now));

        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Equal(2, DownloadCount);
        Assert.Equal([newest, middle], Downloaded(MediaType.Video).Select(item => item.Recording));

        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Equal([newest, middle, oldest], Downloaded(MediaType.Video).Select(item => item.Recording));
    }

    [Fact]
    public async Task DoesNotDownloadAgainWhatTheUserRemovedOrHid()
    {
        var removed = AddFile("[M]", Now.AddHours(-1), Video);
        var hidden = AddFile("[M]", Now.AddHours(-2), Video);
        _library.Add([removed, hidden]);
        _library.MarkRemoved(removed);
        _library.SetHidden(hidden, true);
        var downloader = CreateDownloader();

        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Equal(0, DownloadCount);

        await downloader.DownloadAsync(removed);
        Assert.Equal(removed, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task SkipsWhatTheUserHidDuringTheRound()
    {
        var first = AddFile("[M]", Now.AddHours(-1), Video);
        var second = AddFile("[M]", Now.AddHours(-2), Video);

        await CreateDownloader().RunOnceAsync(onlyNew: true, progress: new SynchronousProgress(status =>
        {
            if (status.Saved is not null)
            {
                _library.SetHidden(second, true);
            }
        }));

        Assert.Equal(first, Assert.Single(Downloaded(MediaType.Video)).Recording);
        Assert.Equal(1, DownloadCount);
    }

    [Fact]
    public async Task ComesBackSoonForARecordingThatJustEnded()
    {
        var video = AddFile("[M]", Now.AddSeconds(-20), Video);
        var time = new TestTime(Now);
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new DownloaderOptions
        {
            ReservedSpace = 0,
            PauseAfterRound = TimeSpan.FromHours(1),
            SettlePause = TimeSpan.FromMilliseconds(10),
        };
        var progress = new SynchronousProgress(status =>
        {
            if (status.State == DownloadState.UpToDate)
            {
                time.Now = Now.AddMinutes(2);
            }

            if (status.Saved is not null)
            {
                source.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new Downloader(new Camera(_fake.Options()), _library, options, time).RunAsync(progress, source.Token, onlyNew: true));

        Assert.Equal(video, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task DownloadsARecordingThatJustEndedOnceItStopsGrowing()
    {
        var growing = AddFile("[M]", Now.AddSeconds(-20), Video, end: Now.AddSeconds(-10));
        var time = new TestTime(Now);
        var downloader = CreateDownloader(time: time);

        await downloader.RunOnceAsync(onlyNew: true);
        time.Now = Now.AddSeconds(5);
        var video = growing with { EndTime = Now };
        _fake.Files[0] = (video, Video);
        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Equal(0, DownloadCount);

        time.Now = Now.AddSeconds(10);
        await downloader.RunOnceAsync(onlyNew: true);
        Assert.Equal(video, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task DownloadsThePhotoOfABirdAtOnce()
    {
        var photo = AddFile("[M]", Now.AddSeconds(-2), Photo, MediaType.Photo, end: Now.AddSeconds(-1));

        await CreateDownloader().RunOnceAsync(onlyNew: true);

        Assert.Equal(photo, Assert.Single(Downloaded(MediaType.Photo)).Recording);
    }

    [Fact]
    public async Task KeepsLookingForTheVideoOfTheBirdThatWokeTheCamera()
    {
        _fake.IsAsleep = true;
        var time = new TestTime(Now);
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new DownloaderOptions
        {
            ReservedSpace = 0,
            RetryInterval = TimeSpan.FromMilliseconds(10),
            PauseAfterRound = TimeSpan.FromHours(1),
            SettlePause = TimeSpan.FromMilliseconds(10),
        };
        Recording? video = null;
        var progress = new SynchronousProgress(status =>
        {
            if (status.State == DownloadState.Unreachable)
            {
                _fake.IsAsleep = false;
            }

            if (status.State == DownloadState.UpToDate)
            {
                video ??= AddFile("[M]", Now.AddSeconds(-8), Video);
                time.Now += TimeSpan.FromSeconds(5);
            }

            if (status.Saved is not null)
            {
                source.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new Downloader(new Camera(_fake.Options()), _library, options, time).RunAsync(progress, source.Token, onlyNew: true));

        Assert.Equal(video, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // No bird, or a video that never comes: not longer than the hold time.
    public async Task StaysConnectedAfterWakingUntilTheVideoIsThere(bool hasVideo)
    {
        _fake.IsAsleep = true;
        var time = new TestTime(Now);
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var options = new DownloaderOptions
        {
            ReservedSpace = 0,
            RetryInterval = TimeSpan.FromMilliseconds(10),
            PauseAfterRound = TimeSpan.FromHours(1),
            SettlePause = TimeSpan.FromMilliseconds(10),
        };
        var rounds = 0;
        var progress = new SynchronousProgress(status =>
        {
            if (status.State == DownloadState.Unreachable)
            {
                _fake.IsAsleep = false;
            }

            if (status.State == DownloadState.UpToDate)
            {
                Assert.True(_fake.OpenSessions >= 1);
                time.Now += TimeSpan.FromSeconds(5);

                if (++rounds == 2 && hasVideo)
                {
                    AddFile("[M]", Now.AddSeconds(-2), Video, end: Now.AddSeconds(8));
                }
            }
        });

        var run = new Downloader(new Camera(_fake.Options()), _library, options, time).RunAsync(progress, source.Token, onlyNew: true);

        // The pause of an hour begins when the session is closed.
        while (rounds < (hasVideo ? 4 : 6) || _fake.OpenSessions > 0)
        {
            await Task.Delay(10, source.Token);
        }

        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(hasVideo ? 4 : 6, rounds);
        Assert.Equal(rounds, _fake.KeepAliveCount);
        Assert.Equal(hasVideo ? 1 : 0, Downloaded(MediaType.Video).Count());
    }

    [Fact]
    public async Task SeesTheNextBirdDuringThePauseAfterARound()
    {
        using var source = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var cameraOptions = _fake.Options();
        var options = new DownloaderOptions
        {
            ReservedSpace = 0,
            RetryInterval = TimeSpan.FromMilliseconds(10),
            PauseAfterRound = TimeSpan.FromHours(1),
        };
        Recording? video = null;
        var progress = new SynchronousProgress(status =>
        {
            if (status.State == DownloadState.UpToDate && video is null)
            {
                _fake.ClosePort();
            }

            if (status.State == DownloadState.Unreachable && video is null)
            {
                video = AddFile("[M]", Now.AddMinutes(-2), Video);
                _fake.OpenPort(cameraOptions.Port);
            }

            if (status.Saved is not null)
            {
                source.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new Downloader(new Camera(cameraOptions), _library, options, new TestTime(Now)).RunAsync(progress, source.Token, onlyNew: true));

        Assert.NotNull(video);
        Assert.Equal(video, Assert.Single(Downloaded(MediaType.Video)).Recording);
    }

    [Fact]
    public async Task KeepsARecordingHiddenWhenTheListIsUpdated()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        await CreateDownloader().RefreshAsync();

        _library.SetHidden(video, true);
        await CreateDownloader().RefreshAsync();
        Assert.True(Assert.Single(_library.GetRecordings(MediaType.Video)).IsHidden);

        _library.SetHidden(video, false);
        Assert.False(Assert.Single(_library.GetRecordings(MediaType.Video)).IsHidden);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)] // An older birdy can set the version back, so the number says nothing about the columns.
    public void OpensADatabaseFromBeforeHiding(int version)
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        _library.Add([video]);
        _library.SetFavorite(video, true);
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(_folder.Path, "birdy.db")};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"ALTER TABLE Recordings DROP COLUMN IsHidden; ALTER TABLE Recordings DROP COLUMN IsRemoved; PRAGMA user_version = {version}";
            command.ExecuteNonQuery();
        }

        _ = new RecordingLibrary(_folder.Path);
        var reopened = new RecordingLibrary(_folder.Path);

        Assert.Equal(new StoredRecording(video, Path: null, IsFavorite: true), Assert.Single(reopened.GetRecordings(MediaType.Video)));
        reopened.SetHidden(video, true);
        Assert.True(Assert.Single(reopened.GetRecordings(MediaType.Video)).IsHidden);
    }

    [Fact]
    public async Task RemembersFavorites()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        await CreateDownloader().RunOnceAsync();

        _library.SetFavorite(video, true);
        Assert.True(Assert.Single(Downloaded(MediaType.Video)).IsFavorite);

        _library.SetFavorite(video, false);
        Assert.False(Assert.Single(Downloaded(MediaType.Video)).IsFavorite);
    }

    [Fact]
    public async Task KeepsTheQueueAfterARestart()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        _fake.DownloadsToDrop = 1;
        await Assert.ThrowsAsync<CameraUnreachableException>(() => CreateDownloader().RunOnceAsync());

        Assert.Equal([video], new RecordingLibrary(_folder.Path).GetPending());
    }

    private IEnumerable<StoredRecording> Downloaded(MediaType media) =>
        _library.GetRecordings(media).Where(item => item.Path is not null);

    private int DownloadCount => _fake.Actions.Count(action => action == "DownloadStart");

    private static DownloaderOptions FastOptions(long reservedSpace = 0) => new()
    {
        RetryInterval = TimeSpan.FromMilliseconds(10),
        PauseAfterRound = TimeSpan.FromMilliseconds(10),
        ReservedSpace = reservedSpace,
    };

    private Downloader CreateDownloader(long reservedSpace = 0, TimeProvider? time = null) =>
        new(new Camera(_fake.Options()), _library, FastOptions(reservedSpace), time ?? new TestTime(Now));

    private Recording AddFile(
        string tag, DateTime begin, byte[] content, MediaType media = MediaType.Video, DateTime? end = null,
        int kilobytes = 1)
    {
        var extension = media == MediaType.Photo ? "jpg" : "h264";
        var recording = new Recording(
            $"/idea0/{begin:yyyy-MM-dd}/001/{begin:HH.mm.ss}{tag}[@d7e][0].{extension}",
            media, begin, end ?? begin.AddSeconds(8), kilobytes);
        _fake.Files.Add((recording, content));

        return recording;
    }

    private sealed class TestTime(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    private sealed class SynchronousProgress(Action<DownloadStatus> report) : IProgress<DownloadStatus>
    {
        public void Report(DownloadStatus value) => report(value);
    }
}
