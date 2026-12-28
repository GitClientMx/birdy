using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using birdy.Core;

namespace birdy.Tests;

/// <summary>A camera on a local port that behaves like the real one, as far as docs/info.md describes it.</summary>
public sealed class FakeCamera : IDisposable
{
    public const string UserName = "test-user";
    public const string Password = "test-password";

    private TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private int _lastSessionId;
    private int _openSessions;

    public FakeCamera()
    {
        _listener.Start();
        _ = AcceptAsync();
    }

    public List<(Recording Recording, byte[] Content)> Files { get; } = [];
    public ConcurrentQueue<string> Actions { get; } = new();
    public int LoginCount => _lastSessionId;
    public int KeepAliveCount { get; private set; }

    /// <summary>How many sessions are open now.</summary>
    public int OpenSessions => _openSessions;

    public bool IsAsleep { get; set; }

    /// <summary>How many downloads the camera breaks off before they start to work.</summary>
    public int DownloadsToDrop { get; set; }

    public bool StaySilent { get; init; }
    public int? RefuseQueryAfterPages { get; init; }

    public CameraOptions Options(string password = Password) => new()
    {
        Host = "127.0.0.1",
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port,
        UserName = UserName,
        Password = password,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        ResponseTimeout = StaySilent ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(5),
    };

    /// <summary>Closes the port, as the real camera does when it sleeps.</summary>
    public void ClosePort() => _listener.Stop();

    public void OpenPort(int port)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                _ = ServeAsync(await _listener.AcceptTcpClientAsync(_stop.Token));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;

        if (IsAsleep)
        {
            return;
        }

        Interlocked.Increment(ref _openSessions);
        var stream = client.GetStream();
        uint sessionId = 0;
        var hasDownloaded = false;
        var pages = 0;

        try
        {
            while (true)
            {
                var packet = await DvripPacket.ReadAsync(stream, _stop.Token);
                var request = JsonNode.Parse(Encoding.UTF8.GetString(packet.Body).TrimEnd('\0', '\n'))!;

                if (StaySilent)
                {
                    continue;
                }

                if (packet.MessageId != 1000)
                {
                    Assert.Equal(sessionId, packet.SessionId);
                    Assert.Equal($"0x{sessionId:x8}", (string?)request["SessionID"]);
                }

                switch (packet.MessageId)
                {
                    case 1000:
                        if ((string?)request["PassWord"] != DvripHash.Compute(Password))
                        {
                            await ReplyAsync(1001, new JsonObject { ["Ret"] = 106 });
                            break;
                        }

                        sessionId = (uint)Interlocked.Increment(ref _lastSessionId);
                        await ReplyAsync(1001, new JsonObject { ["Ret"] = 100, ["SessionID"] = $"0x{sessionId:x8}" });
                        break;

                    case 1006:
                        KeepAliveCount++;
                        await ReplyAsync(1007, new JsonObject { ["Ret"] = 100 });
                        break;

                    case 1440:
                        // A notification in between, which the client has to skip.
                        await ReplyAsync(1504, new JsonObject { ["Name"] = "AlarmInfo" });
                        await ReplyAsync(1441, pages++ >= RefuseQueryAfterPages
                            ? new JsonObject { ["Ret"] = 101 }
                            : Query(request["OPFileQuery"]!));
                        break;

                    case 1424:
                        Actions.Enqueue((string)request["OPPlayBack"]!["Action"]!);
                        await ReplyAsync(1425, new JsonObject { ["Ret"] = hasDownloaded ? 103 : 100 });
                        hasDownloaded = true;
                        break;

                    case 1420:
                        var action = (string)request["OPPlayBack"]!["Action"]!;
                        Actions.Enqueue(action);

                        if (action == "DownloadStart")
                        {
                            var name = (string)request["OPPlayBack"]!["Parameter"]!["FileName"]!;
                            var content = Files.Single(file => file.Recording.FileName == name).Content;
                            await ReplyAsync(1421, new JsonObject { ["Ret"] = 100 });

                            foreach (var chunk in content.Chunk(1000))
                            {
                                await SendAsync(1426, chunk);

                                if (DownloadsToDrop > 0)
                                {
                                    DownloadsToDrop--;
                                    return;
                                }
                            }

                            await SendAsync(1426, []);
                        }

                        break;
                }
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
        }
        finally
        {
            Interlocked.Decrement(ref _openSessions);
        }

        Task ReplyAsync(ushort id, JsonObject answer) =>
            SendAsync(id, Encoding.UTF8.GetBytes(answer.ToJsonString() + "\n\0"));

        async Task SendAsync(ushort id, byte[] body) =>
            await stream.WriteAsync(new DvripPacket(sessionId, 0, id, body).ToBytes(), _stop.Token);
    }

    private JsonObject Query(JsonNode query)
    {
        var begin = DateTime.Parse((string)query["BeginTime"]!);
        var end = DateTime.Parse((string)query["EndTime"]!);
        var media = (string?)query["Type"] == "jpg" ? MediaType.Photo : MediaType.Video;
        var page = Files.Select(file => file.Recording)
            .Where(file => file.Media == media && file.BeginTime >= begin && file.BeginTime <= end)
            .OrderBy(file => file.BeginTime)
            .Take(64)
            .Select(file => (JsonNode)new JsonObject
            {
                ["FileName"] = file.FileName,
                ["BeginTime"] = file.BeginTime.ToString("yyyy-MM-dd HH:mm:ss"),
                ["EndTime"] = file.EndTime.ToString("yyyy-MM-dd HH:mm:ss"),
                ["FileLength"] = $"0x{file.SizeInKilobytes:X8}",
            })
            .ToArray();

        return page.Length == 0
            ? new JsonObject { ["Ret"] = 101 }
            : new JsonObject { ["Ret"] = 100, ["OPFileQuery"] = new JsonArray(page) };
    }
}
