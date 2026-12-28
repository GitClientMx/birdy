using System.Net.Sockets;

namespace birdy.Core;

/// <summary>Reads recordings from the SD card of the camera. Never changes or deletes anything on it.</summary>
public sealed class Camera(CameraOptions options)
{
    /// <summary>Whether the camera is awake. Only connects, without a login: that does not keep the camera awake.</summary>
    public async Task<bool> IsAwakeAsync(CancellationToken cancellationToken = default)
    {
        using var client = new TcpClient();
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(options.ConnectTimeout);

        try
        {
            await client.ConnectAsync(options.Host, options.Port, source.Token);

            return true;
        }
        catch (Exception exception) when (exception is SocketException
            || (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return false;
        }
    }

    /// <summary>Logs in and stays connected until the session is disposed, which may keep the camera awake.</summary>
    public Task<DvripSession> OpenSessionAsync(CancellationToken cancellationToken = default) =>
        DvripSession.OpenAsync(options, cancellationToken);

    /// <summary>Lists the recordings that begin in the given period, oldest first.</summary>
    public async Task<IReadOnlyList<Recording>> ListAsync(
        MediaType media, DateTime from, DateTime to, CancellationToken cancellationToken = default)
    {
        using var session = await DvripSession.OpenAsync(options, cancellationToken);
        var found = new Dictionary<string, Recording>();

        for (var begin = from; begin <= to;)
        {
            var nextMonth = new DateTime(begin.Year, begin.Month, 1).AddMonths(1);
            var end = nextMonth.AddSeconds(-1) < to ? nextMonth.AddSeconds(-1) : to;
            await ListPeriodAsync(session, media, begin, end, found, cancellationToken);
            begin = nextMonth;
        }

        return found.Values.OrderBy(recording => recording.BeginTime).ToList();
    }

    /// <summary>Downloads one file in a session of its own, because a second download in a session is refused.</summary>
    public async Task<byte[]> DownloadAsync(
        Recording recording, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        using var session = await DvripSession.OpenAsync(options, cancellationToken);

        return await session.DownloadAsync(recording, progress, cancellationToken);
    }

    private static async Task ListPeriodAsync(
        DvripSession session, MediaType media, DateTime begin, DateTime end,
        Dictionary<string, Recording> found, CancellationToken cancellationToken)
    {
        for (var isFirstPage = true; ; isFirstPage = false)
        {
            IReadOnlyList<Recording> page;

            try
            {
                page = await session.QueryAsync(media, begin, end, cancellationToken);
            }
            catch (CameraRefusedException) when (isFirstPage)
            {
                // The camera also answers with an error code when a period has no recordings.
                // A later page starts at a recording that exists, so there a refusal is a real error.
                return;
            }

            var countBefore = found.Count;

            foreach (var recording in page)
            {
                found[recording.FileName] = recording;
            }

            if (page.Count < DvripSession.PageSize || found.Count == countBefore)
            {
                return;
            }

            // The next page overlaps this one, because several recordings can begin in the same second.
            begin = page[^1].BeginTime;
        }
    }
}
