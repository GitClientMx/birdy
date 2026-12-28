using System.Net;
using System.Net.Sockets;
using birdy.Core;

namespace birdy.Tests;

public class CameraTests
{
    private static readonly DateTime December = new(2026, 12, 1);
    private static readonly DateTime EndOfDecember = new(2026, 12, 31, 23, 59, 59);

    private static Recording Video(DateTime begin, int number = 0, int kilobytes = 3) => new(
        $"/idea0/{begin:yyyy-MM-dd}/001/{begin:HH.mm.ss}[M][@d7e][{number}].h264",
        MediaType.Video, begin, begin.AddSeconds(8), kilobytes);

    private static byte[] Bytes(int count) => Enumerable.Range(0, count).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task ListsMoreThanOnePageWithoutDuplicates()
    {
        using var fake = new FakeCamera();

        // Two recordings per second, so a page ends between two with the same time.
        for (var i = 0; i < 151; i++)
        {
            fake.Files.Add((Video(December.AddSeconds((i + 1) / 2), i), []));
        }

        var found = await new Camera(fake.Options()).ListAsync(MediaType.Video, December, EndOfDecember);

        Assert.Equal(fake.Files.Select(file => file.Recording).ToHashSet(), found.ToHashSet());
        Assert.Equal(151, found.Count);
    }

    [Fact]
    public async Task ListsSeveralMonthsAndSkipsEmptyOnes()
    {
        using var fake = new FakeCamera();
        var october = Video(new DateTime(2026, 10, 30, 12, 0, 0));
        var december = Video(new DateTime(2026, 12, 26, 15, 51, 5));
        fake.Files.Add((december, []));
        fake.Files.Add((october, []));

        var found = await new Camera(fake.Options()).ListAsync(MediaType.Video, new DateTime(2026, 10, 15), EndOfDecember);

        Assert.Equal([october, december], found);
    }

    [Fact]
    public async Task ReportsARefusalOnALaterPage()
    {
        using var fake = new FakeCamera { RefuseQueryAfterPages = 1 };

        for (var i = 0; i < 100; i++)
        {
            fake.Files.Add((Video(December.AddMinutes(i)), []));
        }

        await Assert.ThrowsAsync<CameraRefusedException>(
            () => new Camera(fake.Options()).ListAsync(MediaType.Video, December, EndOfDecember));
    }

    [Fact]
    public async Task DownloadsEachFileInItsOwnSession()
    {
        using var fake = new FakeCamera();
        var recording = Video(December);
        fake.Files.Add((recording, Bytes(3 * 1024)));
        var camera = new Camera(fake.Options());

        Assert.Equal(Bytes(3 * 1024), await camera.DownloadAsync(recording));
        Assert.Equal(Bytes(3 * 1024), await camera.DownloadAsync(recording));

        Assert.Equal(2, fake.LoginCount);
        Assert.Equal(["Claim", "DownloadStart", "DownloadStop"], fake.Actions.Take(3));
    }

    [Fact]
    public async Task ReportsCode103ForASecondDownloadInOneSession()
    {
        using var fake = new FakeCamera();
        var recording = Video(December);
        fake.Files.Add((recording, Bytes(3 * 1024)));
        using var session = await DvripSession.OpenAsync(fake.Options());
        await session.DownloadAsync(recording);

        var exception = await Assert.ThrowsAsync<CameraRefusedException>(() => session.DownloadAsync(recording));

        Assert.Equal(103, exception.Code);
    }

    [Fact]
    public async Task ReportsAnIncompleteFile()
    {
        using var fake = new FakeCamera();
        var recording = Video(December, kilobytes: 5);
        fake.Files.Add((recording, Bytes(3 * 1024)));

        await Assert.ThrowsAsync<CameraProtocolException>(() => new Camera(fake.Options()).DownloadAsync(recording));
    }

    [Fact]
    public async Task ReportsUnreachableWhenTheConnectionDrops()
    {
        using var fake = new FakeCamera { DropDuringDownload = true };
        var recording = Video(December);
        fake.Files.Add((recording, Bytes(3 * 1024)));

        await Assert.ThrowsAsync<CameraUnreachableException>(() => new Camera(fake.Options()).DownloadAsync(recording));
    }

    [Fact]
    public async Task ReportsUnreachableWhenTheCameraDoesNotAnswer()
    {
        using var fake = new FakeCamera { StaySilent = true };

        await Assert.ThrowsAsync<CameraUnreachableException>(() => DvripSession.OpenAsync(fake.Options()));
    }

    [Fact]
    public async Task ReportsUnreachableWhenTheCameraSleeps()
    {
        // Take a free port and close it again, so the connection is refused.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var options = new CameraOptions { Host = "127.0.0.1", Port = port, UserName = "test-user", Password = "test-password" };

        await Assert.ThrowsAsync<CameraUnreachableException>(() => DvripSession.OpenAsync(options));
    }

    [Fact]
    public async Task ReportsAWrongPasswordSeparately()
    {
        using var fake = new FakeCamera();

        await Assert.ThrowsAsync<CameraLoginException>(() => DvripSession.OpenAsync(fake.Options("wrong-password")));
    }

    [Fact]
    public async Task CancellingIsNotReportedAsUnreachable()
    {
        using var fake = new FakeCamera();
        using var source = new CancellationTokenSource();
        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DvripSession.OpenAsync(fake.Options(), source.Token));
    }
}
