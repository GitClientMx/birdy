namespace birdy.Core;

/// <summary>
/// How to reach the camera. A class and not a record, so ToString never prints the password.
/// </summary>
public sealed class CameraOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = 34567;
    public required string UserName { get; init; }
    public required string Password { get; init; }
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public TimeSpan ResponseTimeout { get; init; } = TimeSpan.FromSeconds(10);
}
