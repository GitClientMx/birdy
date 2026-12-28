using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using birdy.Core;

namespace birdy;

/// <summary>
/// The app's view of a birdy server: it lists recordings, fetches files into a local cache to play them,
/// gets thumbnails, and routes favorite, hidden and remove to the server. The live view does not go through here.
/// </summary>
public sealed class ServerBackend : IDisposable
{
    private readonly HttpClient _http;
    private readonly ServerClient _client;
    private readonly string _cacheFolder;

    public ServerBackend(string address)
    {
        _http = new HttpClient { BaseAddress = new Uri(Normalize(address)), Timeout = TimeSpan.FromMinutes(5) };
        _client = new ServerClient(_http);
        _cacheFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "birdy", "server-cache");
        Directory.CreateDirectory(_cacheFolder);
    }

    public Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken) =>
        _client.GetStatusAsync(cancellationToken);

    public Task<byte[]?> GetThumbnailAsync(string fileName, CancellationToken cancellationToken) =>
        _client.GetThumbnailAsync(fileName, cancellationToken);

    public Task SetFavoriteAsync(string fileName, bool value, CancellationToken cancellationToken = default) =>
        _client.SetFavoriteAsync(fileName, value, cancellationToken);

    public Task SetHiddenAsync(string fileName, bool value, CancellationToken cancellationToken = default) =>
        _client.SetHiddenAsync(fileName, value, cancellationToken);

    public Task RemoveAsync(string fileName, CancellationToken cancellationToken = default) =>
        _client.RemoveAsync(fileName, cancellationToken);

    public Task<bool> RequestDownloadAsync(string fileName, CancellationToken cancellationToken = default) =>
        _client.RequestDownloadAsync(fileName, cancellationToken);

    /// <summary>The recordings the server knows about, with a cache path when the server already has the file.</summary>
    public async Task<List<StoredRecording>> GetListAsync(MediaType media, CancellationToken cancellationToken)
    {
        var recordings = await _client.GetRecordingsAsync(media, cancellationToken);

        return recordings.Select(ToStored).ToList();
    }

    /// <summary>Where a recording's file lives on this computer once fetched. Stable, so a fetch happens only once.</summary>
    public string CachePath(Recording recording)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(recording.FileName)))[..16];

        return Path.Combine(_cacheFolder, hash + (recording.Media == MediaType.Photo ? ".jpg" : ".avi"));
    }

    /// <summary>Fetches the file into the cache and gives its path, or null when the server does not have it yet.</summary>
    public async Task<string?> FetchToCacheAsync(Recording recording, CancellationToken cancellationToken)
    {
        var path = CachePath(recording);

        if (File.Exists(path))
        {
            return path;
        }

        if (await _client.GetFileAsync(recording.FileName, cancellationToken) is not { } bytes)
        {
            return null;
        }

        var temporary = path + ".part";
        await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
        File.Move(temporary, path, overwrite: true);

        return path;
    }

    public void RemoveFromCache(Recording recording)
    {
        try
        {
            if (File.Exists(CachePath(recording)))
            {
                File.Delete(CachePath(recording));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A file still in use is cleaned up on the next start; it is not worth bothering the user.
        }
    }

    public void Dispose() => _http.Dispose();

    private StoredRecording ToStored(RecordingDto dto)
    {
        var recording = new Recording(dto.FileName, dto.Media, dto.BeginTime, dto.EndTime, dto.SizeInKilobytes);

        return new StoredRecording(recording, dto.IsDownloaded ? CachePath(recording) : null, dto.IsFavorite, dto.IsHidden);
    }

    // Accepts "192.168.1.16:8080" as well as a full URL, and always ends in a slash for the relative calls.
    private static string Normalize(string address)
    {
        var trimmed = address.Trim();

        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = "http://" + trimmed;
        }

        return trimmed.EndsWith('/') ? trimmed : trimmed + "/";
    }
}
