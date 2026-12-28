using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace birdy.Core;

/// <summary>
/// Runs go2rtc, which turns the live view of the camera into an RTSP stream that VLC can play.
/// It is only reachable from this computer, and only connects to the camera while someone watches.
/// </summary>
public sealed class LiveServer : IDisposable
{
    private readonly Process _process;

    private LiveServer(Process process, Uri address)
    {
        _process = process;
        Address = address;
    }

    public Uri Address { get; }

    public static async Task<LiveServer> StartAsync(
        string executable, CameraOptions options, CancellationToken cancellationToken = default)
    {
        var port = FindFreePort();
        var configFile = Path.Combine(Path.GetTempPath(), $"birdy-go2rtc-{Guid.NewGuid():N}.yaml");
        LiveServer? server = null;

        try
        {
            await File.WriteAllTextAsync(configFile, CreateConfig(options, port), cancellationToken);
            var process = Process.Start(CreateStartInfo(executable, configFile, options))
                ?? throw new InvalidOperationException("go2rtc did not start.");
            server = new LiveServer(process, new Uri($"rtsp://127.0.0.1:{port}/camera"));
            await server.WaitUntilReadyAsync(port, cancellationToken);

            return server;
        }
        catch
        {
            server?.Dispose();
            throw;
        }
        finally
        {
            File.Delete(configFile);
        }
    }

    /// <summary>
    /// The settings of go2rtc, as JSON because that is also YAML. go2rtc fills in the variables of the login
    /// itself, but only in a file and not in settings on the command line.
    /// </summary>
    public static string CreateConfig(CameraOptions options, int port)
    {
        var source = $"dvrip://${{CAM_USER}}:${{CAM_PASS}}@{options.Host}:{options.Port}?channel=0&subtype=0";

        return $$$"""
            {"api":{"listen":""},"webrtc":{"listen":""},"rtsp":{"listen":"127.0.0.1:{{{port}}}"},"streams":{"camera":"{{{source}}}"}}
            """;
    }

    /// <summary>
    /// The login goes through the environment, so it is not in a file or in the arguments, which others can read.
    /// </summary>
    public static ProcessStartInfo CreateStartInfo(string executable, string configFile, CameraOptions options)
    {
        return new ProcessStartInfo(executable)
        {
            ArgumentList = { "-config", configFile },
            Environment =
            {
                ["CAM_USER"] = Uri.EscapeDataString(options.UserName),
                ["CAM_PASS"] = Uri.EscapeDataString(options.Password),
            },
            UseShellExecute = false,
            CreateNoWindow = true,
        };
    }

    public void Dispose()
    {
        try
        {
            _process.Kill();
        }
        catch (InvalidOperationException)
        {
            // It has already stopped.
        }

        _process.Dispose();
    }

    private async Task WaitUntilReadyAsync(int port, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 50 && !_process.HasExited; attempt++)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);

                return;
            }
            catch (SocketException)
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        throw new InvalidOperationException("go2rtc did not start.");
    }

    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
