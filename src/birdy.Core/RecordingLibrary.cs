using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace birdy.Core;

/// <summary>A downloaded recording. FrameCount is 0 for a photo; AudioPath is null when there is no sound.</summary>
public sealed record StoredRecording(Recording Recording, string Path, string? AudioPath, int FrameCount);

/// <summary>
/// The recordings on this computer: files in a folder, and a database that also knows what still has to be downloaded.
/// </summary>
public sealed class RecordingLibrary
{
    /// <summary>After this many refusals or damaged downloads a recording is no longer tried.</summary>
    public const int MaxRefusals = 5;

    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";

    private readonly string _folder;
    private readonly string _connectionString;

    public RecordingLibrary(string folder)
    {
        _folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(_folder);
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_folder, "birdy.db"),
            Pooling = false,
        }.ToString();

        // Paths are relative to the folder, so the user can move it.
        Execute("""
            CREATE TABLE IF NOT EXISTS Recordings (
                FileName TEXT PRIMARY KEY,
                Media INTEGER NOT NULL,
                BeginTime TEXT NOT NULL,
                EndTime TEXT NOT NULL,
                SizeInKilobytes INTEGER NOT NULL,
                Attempts INTEGER NOT NULL DEFAULT 0,
                Refusals INTEGER NOT NULL DEFAULT 0,
                Path TEXT,
                AudioPath TEXT,
                FrameCount INTEGER NOT NULL DEFAULT 0
            );
            PRAGMA user_version = 1;
            """);
    }

    public long FreeSpace => new DriveInfo(_folder).AvailableFreeSpace;

    /// <summary>Remembers recordings that are on the camera. What was downloaded already stays as it is.</summary>
    public void Add(IEnumerable<Recording> recordings)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        foreach (var recording in recordings)
        {
            using var command = CreateCommand(connection, """
                INSERT INTO Recordings (FileName, Media, BeginTime, EndTime, SizeInKilobytes)
                VALUES ($fileName, $media, $begin, $end, $size)
                ON CONFLICT (FileName) DO UPDATE SET EndTime = $end, SizeInKilobytes = $size WHERE Path IS NULL
                """,
                ("$fileName", recording.FileName),
                ("$media", (int)recording.Media),
                ("$begin", FormatTime(recording.BeginTime)),
                ("$end", FormatTime(recording.EndTime)),
                ("$size", recording.SizeInKilobytes));
            command.Transaction = transaction;
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public DateTime? LatestBeginTime(MediaType media)
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection, "SELECT MAX(BeginTime) FROM Recordings WHERE Media = $media", ("$media", (int)media));

        return command.ExecuteScalar() is string time ? ParseTime(time) : null;
    }

    /// <summary>
    /// What still has to be downloaded: photos, then motion videos, then the rest, each newest first.
    /// Recordings that failed before come last, so they never hold up the others.
    /// </summary>
    public IReadOnlyList<Recording> GetPending()
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection,
            "SELECT * FROM Recordings WHERE Path IS NULL AND Refusals < $max ORDER BY Attempts, BeginTime DESC",
            ("$max", MaxRefusals));
        using var reader = command.ExecuteReader();
        var pending = new List<(int Attempts, Recording Recording)>();

        while (reader.Read())
        {
            pending.Add((reader.GetInt32(reader.GetOrdinal("Attempts")), ReadRecording(reader)));
        }

        // OrderBy is stable, so the order of the query remains within a group.
        return pending.OrderBy(item => item.Attempts).ThenBy(item => Priority(item.Recording))
            .Select(item => item.Recording).ToList();
    }

    public IReadOnlyList<StoredRecording> GetDownloaded(MediaType media)
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection,
            "SELECT * FROM Recordings WHERE Path IS NOT NULL AND Media = $media ORDER BY BeginTime DESC",
            ("$media", (int)media));
        using var reader = command.ExecuteReader();
        var downloaded = new List<StoredRecording>();

        while (reader.Read())
        {
            var audio = reader.GetOrdinal("AudioPath");
            downloaded.Add(new StoredRecording(
                ReadRecording(reader),
                Path.Combine(_folder, reader.GetString(reader.GetOrdinal("Path"))),
                reader.IsDBNull(audio) ? null : Path.Combine(_folder, reader.GetString(audio)),
                reader.GetInt32(reader.GetOrdinal("FrameCount"))));
        }

        return downloaded;
    }

    /// <summary>Takes the photo or video out of a downloaded file and stores it.</summary>
    public void Save(Recording recording, byte[] file)
    {
        var path = RelativePath(recording);
        string? audioPath = null;
        var frameCount = 0;

        if (recording.Media == MediaType.Photo)
        {
            WriteFile(path, MediaParser.ExtractPhoto(file)
                ?? throw new CameraProtocolException("The file does not contain a photo."));
        }
        else
        {
            var content = MediaParser.ParseVideo(file);
            frameCount = content.FrameCount;

            if (frameCount == 0)
            {
                throw new CameraProtocolException("The file does not contain a video.");
            }

            if (content.Audio.Length > 0)
            {
                audioPath = Path.ChangeExtension(path, ".alaw");
                WriteFile(audioPath, content.Audio);
            }

            WriteFile(path, content.Video);
        }

        Execute(
            "UPDATE Recordings SET Path = $path, AudioPath = $audio, FrameCount = $frames WHERE FileName = $fileName",
            ("$path", path), ("$audio", audioPath), ("$frames", frameCount), ("$fileName", recording.FileName));
    }

    /// <summary>
    /// Moves a recording to the end of the queue. Only a refusal counts towards <see cref="MaxRefusals"/>:
    /// when the camera falls asleep, that says nothing about the file.
    /// </summary>
    public void MarkFailed(Recording recording, bool isRefusal) =>
        Execute(
            "UPDATE Recordings SET Attempts = Attempts + 1, Refusals = Refusals + $refusal WHERE FileName = $fileName",
            ("$refusal", isRefusal ? 1 : 0), ("$fileName", recording.FileName));

    private static int Priority(Recording recording) =>
        recording.Media == MediaType.Photo ? 0 : recording.Trigger == RecordingTrigger.Motion ? 1 : 2;

    // The name on the camera is only used through a hash: it is unique, but may hold characters that a path cannot.
    private static string RelativePath(Recording recording)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recording.FileName)))[..8];
        var (folder, extension) = recording.Media == MediaType.Photo ? ("photos", "jpg") : ("videos", "h265");
        var date = recording.BeginTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var time = recording.BeginTime.ToString("HH-mm-ss", CultureInfo.InvariantCulture);

        return Path.Combine(folder, date, $"{time}_{hash}.{extension}");
    }

    // Renaming is the last step, so a file with its final name is always complete.
    private void WriteFile(string relativePath, byte[] content)
    {
        var path = Path.Combine(_folder, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path + ".part", content);
        File.Move(path + ".part", path, overwrite: true);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        return connection;
    }

    private void Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Open();
        using var command = CreateCommand(connection, sql, parameters);
        command.ExecuteNonQuery();
    }

    private static SqliteCommand CreateCommand(
        SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;

        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static Recording ReadRecording(SqliteDataReader reader) => new(
        reader.GetString(reader.GetOrdinal("FileName")),
        (MediaType)reader.GetInt32(reader.GetOrdinal("Media")),
        ParseTime(reader.GetString(reader.GetOrdinal("BeginTime"))),
        ParseTime(reader.GetString(reader.GetOrdinal("EndTime"))),
        reader.GetInt32(reader.GetOrdinal("SizeInKilobytes")));

    private static string FormatTime(DateTime value) => value.ToString(TimeFormat, CultureInfo.InvariantCulture);

    private static DateTime ParseTime(string value) => DateTime.ParseExact(value, TimeFormat, CultureInfo.InvariantCulture);
}
