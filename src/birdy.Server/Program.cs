using birdy.Core;
using birdy.Server;

// A small service for the always-on home server. It keeps a library of the recordings up to date on its own,
// so nothing is missed while the desktop app is closed, and lets the app read that library over the network.
// It has no login of its own: keep it on the home network and never expose it to the internet, like the camera.

var builder = WebApplication.CreateBuilder(args);

var libraryFolder = Environment.GetEnvironmentVariable("BIRDY_LIBRARY") ?? "/library";
var autoFetch = Environment.GetEnvironmentVariable("BIRDY_AUTOFETCH") != "0";

builder.Services.AddSingleton(_ => new RecordingLibrary(libraryFolder));
builder.Services.AddSingleton(_ => ReadCameraOptions());
builder.Services.AddSingleton(provider => new Camera(provider.GetRequiredService<CameraOptions>()));
builder.Services.AddSingleton(provider => new Downloader(
    provider.GetRequiredService<Camera>(), provider.GetRequiredService<RecordingLibrary>()));
builder.Services.AddSingleton<StatusHolder>();
builder.Services.AddSingleton(provider => new ThumbnailMaker(
    provider.GetRequiredService<RecordingLibrary>(),
    Environment.GetEnvironmentVariable("BIRDY_FFMPEG") ?? "ffmpeg"));
builder.Services.AddSingleton(new FetchOptions(autoFetch));
builder.Services.AddHostedService<FetchService>();

var app = builder.Build();

app.MapGet("/api/health", () => "ok");

app.MapGet("/api/status", (RecordingLibrary library, StatusHolder status) =>
{
    var last = status.Last;

    return new StatusDto(last.State.ToString(), last.Completed, last.Total, last.Percent, library.GetPending().Count);
});

app.MapGet("/api/recordings", (RecordingLibrary library, string media) =>
    Enum.TryParse<MediaType>(media, ignoreCase: true, out var type)
        ? Results.Ok(library.GetRecordings(type).Select(RecordingDto.From))
        : Results.BadRequest("media must be video or photo"));

app.MapGet("/api/file", (RecordingLibrary library, string name) =>
{
    if (library.Find(name) is not { Path: { } path } || !File.Exists(path))
    {
        return Results.NotFound();
    }

    var type = path.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ? "image/jpeg" : "video/x-msvideo";

    return Results.File(path, type, enableRangeProcessing: true);
});

app.MapGet("/api/thumbnail", async (ThumbnailMaker thumbnails, string name, CancellationToken cancellationToken) =>
    await thumbnails.GetAsync(name, cancellationToken) is { } path && File.Exists(path)
        ? Results.File(path, "image/jpeg")
        : Results.NotFound());

app.MapPost("/api/favorite", (RecordingLibrary library, ToggleRequest request) =>
    Apply(library, request.FileName, stored => library.SetFavorite(stored.Recording, request.Value)));

app.MapPost("/api/hidden", (RecordingLibrary library, ToggleRequest request) =>
    Apply(library, request.FileName, stored => library.SetHidden(stored.Recording, request.Value)));

app.MapPost("/api/removed", (RecordingLibrary library, NameRequest request) =>
    Apply(library, request.FileName, stored =>
    {
        library.MarkRemoved(stored.Recording);

        if (stored.Path is not null && File.Exists(stored.Path))
        {
            File.Delete(stored.Path);
        }
    }));

app.MapPost("/api/download", async (Downloader downloader, RecordingLibrary library, NameRequest request, CancellationToken cancellationToken) =>
{
    if (library.Find(request.FileName) is not { } stored)
    {
        return Results.NotFound();
    }

    if (stored.Path is not null)
    {
        return Results.Ok();
    }

    try
    {
        await downloader.DownloadNowAsync(stored.Recording, cancellationToken: cancellationToken);

        return Results.Ok();
    }
    catch (CameraUnreachableException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable); // The camera sleeps; wake it and try again.
    }
    catch (CameraException)
    {
        return Results.StatusCode(StatusCodes.Status502BadGateway);
    }
});

app.Run();

static IResult Apply(RecordingLibrary library, string fileName, Action<StoredRecording> change)
{
    if (library.Find(fileName) is not { } stored)
    {
        return Results.NotFound();
    }

    change(stored);

    return Results.Ok();
}

static CameraOptions ReadCameraOptions() => new()
{
    Host = Environment.GetEnvironmentVariable("BIRDY_CAMERA_HOST") ?? "127.0.0.1",
    Port = int.TryParse(Environment.GetEnvironmentVariable("BIRDY_CAMERA_PORT"), out var port) ? port : 34567,
    UserName = Environment.GetEnvironmentVariable("BIRDY_CAMERA_USER") ?? "",
    Password = Environment.GetEnvironmentVariable("BIRDY_CAMERA_PASSWORD") ?? "",
};

/// <summary>Whether the background fetcher runs. Off in tests, so downloads happen only when a test asks.</summary>
public sealed record FetchOptions(bool Enabled);

/// <summary>Keeps the latest thing the fetcher reported, so the status endpoint can read it.</summary>
public sealed class StatusHolder
{
    private volatile DownloadStatus _last = new(DownloadState.Unreachable);

    public DownloadStatus Last => _last;

    public void Update(DownloadStatus status) => _last = status;
}

/// <summary>Runs the downloader for the whole life of the service, catching every recording as the camera wakes.</summary>
public sealed class FetchService(Downloader downloader, StatusHolder status, FetchOptions options) : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        options.Enabled
            ? downloader.RunAsync(new Progress<DownloadStatus>(status.Update), stoppingToken, onlyNew: true)
            : Task.CompletedTask;
}

public partial class Program;
