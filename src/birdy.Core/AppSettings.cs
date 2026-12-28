using System.Text.Json;

namespace birdy.Core;

/// <summary>The settings of the app. The user name and password are not here but in <see cref="CredentialStore"/>.</summary>
public sealed record AppSettings
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>The variable BIRDY_SETTINGS points to another file, to try the app without touching the real settings.</summary>
    public static string DefaultPath { get; } = Environment.GetEnvironmentVariable("BIRDY_SETTINGS") ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "birdy", "settings.json");

    public string CameraHost { get; init; } = "";
    public int CameraPort { get; init; } = 34567;
    /// <summary>A birdy server to read the library from, like http://192.168.1.16:8080. Empty means talk to the camera directly.</summary>
    public string ServerAddress { get; init; } = "";
    /// <summary>The go2rtc program for the live view, or empty when the user did not choose it.</summary>
    public string Go2RtcPath { get; init; } = "";
    /// <summary>Whether new recordings are downloaded without asking, as soon as the camera is awake.</summary>
    public bool DownloadNew { get; init; } = true;
    public string LibraryFolder { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "birdy");

    public static AppSettings Load(string path) =>
        File.Exists(path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings() : new AppSettings();

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path + ".part", JsonSerializer.Serialize(this, JsonOptions));
        File.Move(path + ".part", path, overwrite: true);
    }
}
