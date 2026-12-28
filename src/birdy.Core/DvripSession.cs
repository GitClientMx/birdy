using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace birdy.Core;

/// <summary>
/// One logged-in connection. The camera allows a single download per session; a second one gets code 103.
/// </summary>
public sealed class DvripSession : IDisposable
{
    public const int PageSize = 64;

    private const ushort Login = 1000;
    private const ushort Playback = 1420;
    private const ushort PlaybackClaim = 1424;
    private const ushort PlaybackData = 1426;
    private const ushort FileQuery = 1440;
    private const ushort KeepAlive = 1006;
    private const int Ok = 100;
    private const long MaxFileLength = 1_000_000_000;
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    // The default encoder writes characters such as + and & as \u escapes, which the camera may not understand.
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly TcpClient _client = new();
    private readonly CameraOptions _options;
    private uint _sessionId;
    private uint _sequence;

    private DvripSession(CameraOptions options) => _options = options;

    private string SessionIdText => $"0x{_sessionId:x8}";

    public static async Task<DvripSession> OpenAsync(CameraOptions options, CancellationToken cancellationToken = default)
    {
        var session = new DvripSession(options);

        try
        {
            await session.ConnectAsync(cancellationToken);
            await session.LoginAsync(cancellationToken);

            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Asks for one page of at most <see cref="PageSize"/> recordings, oldest first.
    /// </summary>
    public async Task<IReadOnlyList<Recording>> QueryAsync(
        MediaType media, DateTime begin, DateTime end, CancellationToken cancellationToken = default)
    {
        var answer = await AskAsync(FileQuery, new JsonObject
        {
            ["Name"] = "OPFileQuery",
            ["SessionID"] = SessionIdText,
            ["OPFileQuery"] = new JsonObject
            {
                ["BeginTime"] = FormatTime(begin),
                ["EndTime"] = FormatTime(end),
                ["Channel"] = 0,
                ["DriverTypeMask"] = "0x0000FFFF",
                ["Event"] = "*",
                ["StreamType"] = "0x00000000",
                ["Type"] = media == MediaType.Photo ? "jpg" : "h264",
            },
        }, cancellationToken);

        ThrowIfRefused(answer, "the list of recordings");

        return Parse(() => answer["OPFileQuery"] is JsonArray files
            ? files.Select(file => ToRecording(file!, media)).ToList()
            : []);
    }

    /// <summary>Downloads a file as the camera stores it. Use <see cref="MediaParser"/> to get the video or photo out.</summary>
    /// <param name="progress">Gets the number of bytes received so far.</param>
    public async Task<byte[]> DownloadAsync(
        Recording recording, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        ThrowIfRefused(await AskAsync(PlaybackClaim, PlaybackRequest("Claim", recording), cancellationToken), "the file");
        await SendAsync(Playback, PlaybackRequest("DownloadStart", recording), cancellationToken);

        using var file = new MemoryStream();

        while (true)
        {
            var packet = await ReceiveAsync(id => id is PlaybackData or Playback + 1, cancellationToken);

            if (packet.MessageId == Playback + 1)
            {
                ThrowIfRefused(ParseJson(packet), "the download");
                continue;
            }

            if (packet.Body.Length == 0)
            {
                break;
            }

            if (file.Length + packet.Body.Length > MaxFileLength)
            {
                throw new CameraProtocolException("The file is too large.");
            }

            file.Write(packet.Body);
            progress?.Report(file.Length);
        }

        // FileLength is in whole kilobytes, so the last one may be incomplete.
        if (file.Length <= (recording.SizeInKilobytes - 1) * 1024L)
        {
            throw new CameraProtocolException(
                $"The file is incomplete: {file.Length} of {recording.SizeInKilobytes * 1024L} bytes.");
        }

        await StopDownloadAsync(recording, cancellationToken);

        return file.ToArray();
    }

    /// <summary>Tells the camera that this session is still in use. Does not wait for an answer.</summary>
    public Task KeepAliveAsync(CancellationToken cancellationToken = default) =>
        SendAsync(KeepAlive, new JsonObject { ["Name"] = "KeepAlive", ["SessionID"] = SessionIdText }, cancellationToken);

    public void Dispose() => _client.Dispose();

    private async Task ConnectAsync(CancellationToken cancellationToken) =>
        await GuardAsync(async token =>
        {
            await _client.ConnectAsync(_options.Host, _options.Port, token);
            return true;
        }, _options.ConnectTimeout, cancellationToken);

    private async Task LoginAsync(CancellationToken cancellationToken)
    {
        var answer = await AskAsync(Login, new JsonObject
        {
            ["EncryptType"] = "MD5",
            ["LoginType"] = "DVRIP-Web",
            ["UserName"] = _options.UserName,
            ["PassWord"] = DvripHash.Compute(_options.Password),
        }, cancellationToken);

        var code = ResultCode(answer);

        if (code != Ok)
        {
            throw new CameraLoginException(code);
        }

        _sessionId = Parse(() => (uint)ParseHex(answer["SessionID"]!.GetValue<string>()));
    }

    private async Task StopDownloadAsync(Recording recording, CancellationToken cancellationToken)
    {
        try
        {
            // The camera does not seem to answer this, so give it a moment instead of waiting for a reply.
            await SendAsync(Playback, PlaybackRequest("DownloadStop", recording), cancellationToken);
            await Task.Delay(200, cancellationToken);
        }
        catch (CameraUnreachableException)
        {
            // The file is already complete.
        }
    }

    private JsonObject PlaybackRequest(string action, Recording recording) => new()
    {
        ["Name"] = "OPPlayBack",
        ["SessionID"] = SessionIdText,
        ["OPPlayBack"] = new JsonObject
        {
            ["Action"] = action,
            ["StartTime"] = FormatTime(recording.BeginTime),
            ["EndTime"] = FormatTime(recording.EndTime),
            ["Parameter"] = new JsonObject
            {
                ["PlayMode"] = "ByName",
                ["FileName"] = recording.FileName,
                ["StreamType"] = 0,
                ["Value"] = 0,
                ["TransMode"] = "TCP",
            },
        },
    };

    private async Task<JsonNode> AskAsync(ushort messageId, JsonObject request, CancellationToken cancellationToken)
    {
        await SendAsync(messageId, request, cancellationToken);

        return ParseJson(await ReceiveAsync(id => id == messageId + 1, cancellationToken));
    }

    private Task SendAsync(ushort messageId, JsonObject request, CancellationToken cancellationToken)
    {
        var body = Encoding.UTF8.GetBytes(request.ToJsonString(JsonOptions) + "\n\0");
        var packet = new DvripPacket(_sessionId, _sequence++, messageId, body);

        return GuardAsync(async token =>
        {
            await _client.GetStream().WriteAsync(packet.ToBytes(), token);
            return true;
        }, _options.ResponseTimeout, cancellationToken);
    }

    /// <summary>Waits for a message that is wanted and skips others, such as notifications in between.</summary>
    private Task<DvripPacket> ReceiveAsync(Func<int, bool> isWanted, CancellationToken cancellationToken) =>
        GuardAsync(async token =>
        {
            while (true)
            {
                var packet = await DvripPacket.ReadAsync(_client.GetStream(), token);

                if (isWanted(packet.MessageId))
                {
                    return packet;
                }
            }
        }, _options.ResponseTimeout, cancellationToken);

    private static async Task<T> GuardAsync<T>(
        Func<CancellationToken, Task<T>> action, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);

        try
        {
            return await action(source.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new CameraUnreachableException("The camera did not answer in time.", exception);
        }
        catch (Exception exception) when (exception is IOException or SocketException)
        {
            throw new CameraUnreachableException("The camera is not reachable.", exception);
        }
    }

    private static void ThrowIfRefused(JsonNode answer, string request)
    {
        var code = ResultCode(answer);

        if (code != Ok)
        {
            throw new CameraRefusedException(request, code);
        }
    }

    private static int ResultCode(JsonNode answer) => Parse(() => answer["Ret"]!.GetValue<int>());

    private static JsonNode ParseJson(DvripPacket packet) =>
        Parse(() => JsonNode.Parse(Encoding.UTF8.GetString(packet.Body).TrimEnd('\0', '\n', '\r'))!);

    private static Recording ToRecording(JsonNode file, MediaType media) => new(
        file["FileName"]!.GetValue<string>(),
        media,
        ParseTime(file["BeginTime"]!.GetValue<string>()),
        ParseTime(file["EndTime"]!.GetValue<string>()),
        ParseHex(file["FileLength"]!.GetValue<string>()));

    private static T Parse<T>(Func<T> parse)
    {
        try
        {
            return parse();
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException
            or NullReferenceException or OverflowException or ArgumentException)
        {
            throw new CameraProtocolException("The answer of the camera is unreadable, it may be encrypted.", exception);
        }
    }

    private static int ParseHex(string value) => Convert.ToInt32(value, 16);

    private static DateTime ParseTime(string value) => DateTime.ParseExact(value, TimeFormat, CultureInfo.InvariantCulture);

    private static string FormatTime(DateTime value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);
}
