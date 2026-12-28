using birdy.Core;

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

        var storedPhoto = Assert.Single(_library.GetDownloaded(MediaType.Photo));
        Assert.Equal(photo, storedPhoto.Recording);
        Assert.Equal(Photo, File.ReadAllBytes(storedPhoto.Path));
        var storedVideo = Assert.Single(_library.GetDownloaded(MediaType.Video));
        Assert.Equal(video, storedVideo.Recording);
        Assert.Equal(
            AviWriter.Write(MediaParser.ParseVideo(Video).Blocks, TimeSpan.FromSeconds(8)),
            File.ReadAllBytes(storedVideo.Path));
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
        Assert.Equal([motion], _library.GetDownloaded(MediaType.Video).Select(item => item.Recording));

        time.Now = Now.AddMinutes(5);
        await downloader.RunOnceAsync();
        Assert.Equal([motion, live], _library.GetDownloaded(MediaType.Video).Select(item => item.Recording));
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
        Assert.Equal(2, _library.GetDownloaded(MediaType.Video).Count);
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

        Assert.Equal(good, Assert.Single(_library.GetDownloaded(MediaType.Video)).Recording);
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
        Assert.Equal(_library.GetDownloaded(MediaType.Video), saved);
    }

    [Fact]
    public async Task RemembersFavorites()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        await CreateDownloader().RunOnceAsync();

        _library.SetFavorite(video, true);
        Assert.True(Assert.Single(_library.GetDownloaded(MediaType.Video)).IsFavorite);

        _library.SetFavorite(video, false);
        Assert.False(Assert.Single(_library.GetDownloaded(MediaType.Video)).IsFavorite);
    }

    [Fact]
    public async Task KeepsTheQueueAfterARestart()
    {
        var video = AddFile("[M]", Now.AddHours(-1), Video);
        _fake.DownloadsToDrop = 1;
        await Assert.ThrowsAsync<CameraUnreachableException>(() => CreateDownloader().RunOnceAsync());

        Assert.Equal([video], new RecordingLibrary(_folder.Path).GetPending());
    }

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
        string tag, DateTime begin, byte[] content, MediaType media = MediaType.Video, DateTime? end = null)
    {
        var extension = media == MediaType.Photo ? "jpg" : "h264";
        var recording = new Recording(
            $"/idea0/{begin:yyyy-MM-dd}/001/{begin:HH.mm.ss}{tag}[@d7e][0].{extension}",
            media, begin, end ?? begin.AddSeconds(8), 1);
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
