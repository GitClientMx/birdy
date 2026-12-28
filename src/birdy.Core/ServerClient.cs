using System.Net;
using System.Net.Http.Json;

namespace birdy.Core;

/// <summary>
/// Talks to a birdy server over HTTP, so the app can show a library that the server keeps up to date.
/// The <see cref="HttpClient"/> must have a BaseAddress like http://192.168.1.16:8080/ (with the trailing slash).
/// </summary>
public sealed class ServerClient(HttpClient http)
{
    public async Task<StatusDto> GetStatusAsync(CancellationToken cancellationToken = default) =>
        await http.GetFromJsonAsync<StatusDto>("api/status", cancellationToken)
            ?? throw new InvalidOperationException("The server gave no status.");

    public async Task<IReadOnlyList<RecordingDto>> GetRecordingsAsync(
        MediaType media, CancellationToken cancellationToken = default) =>
        await http.GetFromJsonAsync<List<RecordingDto>>($"api/recordings?media={media}", cancellationToken) ?? [];

    /// <summary>The photo or video, or null when the server does not have it downloaded yet.</summary>
    public async Task<byte[]?> GetFileAsync(string fileName, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(
            $"api/file?name={Uri.EscapeDataString(fileName)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    /// <summary>A small image for the recording, or null when the server has none (for example a video not downloaded yet).</summary>
    public async Task<byte[]?> GetThumbnailAsync(string fileName, CancellationToken cancellationToken = default)
    {
        using var response = await http.GetAsync(
            $"api/thumbnail?name={Uri.EscapeDataString(fileName)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsByteArrayAsync(cancellationToken);
    }

    public Task SetFavoriteAsync(string fileName, bool value, CancellationToken cancellationToken = default) =>
        PostAsync("api/favorite", new ToggleRequest(fileName, value), cancellationToken);

    public Task SetHiddenAsync(string fileName, bool value, CancellationToken cancellationToken = default) =>
        PostAsync("api/hidden", new ToggleRequest(fileName, value), cancellationToken);

    public Task RemoveAsync(string fileName, CancellationToken cancellationToken = default) =>
        PostAsync("api/removed", new NameRequest(fileName), cancellationToken);

    /// <summary>Asks the server to download one recording now. False when the camera sleeps, so the user can wake it.</summary>
    public async Task<bool> RequestDownloadAsync(string fileName, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("api/download", new NameRequest(fileName), cancellationToken);

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            return false;
        }

        response.EnsureSuccessStatusCode();

        return true;
    }

    private async Task PostAsync<T>(string path, T body, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync(path, body, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
