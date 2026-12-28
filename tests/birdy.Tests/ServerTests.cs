using System.Net;
using System.Net.Http.Json;
using birdy.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace birdy.Tests;

public sealed class ServerTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 28, 12, 0, 0);

    private readonly TemporaryFolder _folder = new();
    private readonly FakeCamera _fake = new();
    private readonly RecordingLibrary _library;
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public ServerTests()
    {
        _library = new RecordingLibrary(_folder.Path);
        _fake.IsAsleep = true;

        // Use the test's camera and library, and keep the background fetcher off so a download happens only on request.
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(_library);
                services.AddSingleton(new Camera(_fake.Options()));
                services.AddSingleton(new Downloader(new Camera(_fake.Options()), _library, new DownloaderOptions { ReservedSpace = 0 }));
                services.AddSingleton(new FetchOptions(false));
            }));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        _fake.Dispose();
        _folder.Dispose();
    }

    [Fact]
    public async Task ListsTheKnownRecordingsNewestFirst()
    {
        _library.Add([Motion(Now.AddHours(-2)), Motion(Now.AddHours(-1))]);

        var recordings = await _client.GetFromJsonAsync<List<RecordingDto>>("/api/recordings?media=video");

        Assert.NotNull(recordings);
        Assert.Equal(Now.AddHours(-1), recordings[0].BeginTime);
        Assert.All(recordings, recording => Assert.False(recording.IsDownloaded));
    }

    [Fact]
    public async Task ReportsHowManyRecordingsAreStillOnTheCamera()
    {
        _library.Add([Motion(Now.AddHours(-1))]);

        var status = await _client.GetFromJsonAsync<StatusDto>("/api/status");

        Assert.NotNull(status);
        Assert.Equal(1, status.OnCamera);
    }

    [Fact]
    public async Task MarksAFavorite()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);

        var response = await _client.PostAsJsonAsync("/api/favorite", new ToggleRequest(recording.FileName, true));
        response.EnsureSuccessStatusCode();

        Assert.True(_library.Find(recording.FileName)!.IsFavorite);
    }

    [Fact]
    public async Task DoesNotHaveAFileThatIsNotDownloadedYet()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);

        var response = await _client.GetAsync($"/api/file?name={Uri.EscapeDataString(recording.FileName)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AsksToWakeTheCameraWhenItSleeps()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);

        var response = await _client.PostAsJsonAsync("/api/download", new NameRequest(recording.FileName));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task TheClientReadsTheListAndSetsAFavorite()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);
        var client = new ServerClient(_client);

        await client.SetFavoriteAsync(recording.FileName, true);
        var recordings = await client.GetRecordingsAsync(MediaType.Video);

        Assert.True(Assert.Single(recordings).IsFavorite);
    }

    [Fact]
    public async Task TheClientHasNoFileYetAndIsToldToWakeTheCamera()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);
        var client = new ServerClient(_client);

        Assert.Null(await client.GetFileAsync(recording.FileName));
        Assert.False(await client.RequestDownloadAsync(recording.FileName));
    }

    [Fact]
    public async Task HasNoThumbnailForAVideoThatIsNotDownloadedYet()
    {
        var recording = Motion(Now.AddHours(-1));
        _library.Add([recording]);

        Assert.Null(await new ServerClient(_client).GetThumbnailAsync(recording.FileName));
    }

    private static Recording Motion(DateTime begin) => new(
        $"/idea0/{begin:yyyy-MM-dd}/001/{begin:HH.mm.ss}[M][@d7e][0].h264", MediaType.Video, begin, begin.AddSeconds(8), 1);
}
