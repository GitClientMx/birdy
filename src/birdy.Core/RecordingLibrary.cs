using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace birdy.Core;

/// <summary>A known recording. Path is a JPEG or an AVI file, or null when it is only on the camera.</summary>
public sealed record StoredRecording(Recording Recording, string? Path, bool IsFavorite, bool IsHidden = false);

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
                IsFavorite INTEGER NOT NULL DEFAULT 0,
                IsHidden INTEGER NOT NULL DEFAULT 0,
                IsRemoved INTEGER NOT NULL DEFAULT 0
            );
            PRAGMA user_version = 3;
            """);
        AddMissingColumns();
    }

    public long FreeSpace => new DriveInfo(_folder).AvailableFreeSpace;

    // Looks at the columns and not at user_version, because an older birdy sets that back to 1.
    private void AddMissingColumns()
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        foreach (var column in new[] { "IsHidden", "IsRemoved" })
        {
            using var command = CreateCommand(
                connection, $"SELECT COUNT(*) FROM pragma_table_info('Recordings') WHERE name = '{column}'");
            command.Transaction = transaction;

            if (command.ExecuteScalar() is 0L)
            {
                command.CommandText = $"ALTER TABLE Recordings ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0";
                command.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    /// <summary>
    /// Remembers recordings that are on the camera, and returns those that are new.
    /// What was downloaded already stays as it is.
    /// </summary>
    public IReadOnlyList<Recording> Add(IEnumerable<Recording> recordings)
    {
        var added = new List<Recording>();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        foreach (var recording in recordings)
        {
            using var command = CreateCommand(connection, """
                SELECT NOT EXISTS (SELECT 1 FROM Recordings WHERE FileName = $fileName);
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

            if (command.ExecuteScalar() is 1L)
            {
                added.Add(recording);
            }
        }

        transaction.Commit();

        return added;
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
    /// What the user removed or hid is not wanted, so it is not in here.
    /// </summary>
    public IReadOnlyList<Recording> GetPending()
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection,
            """
            SELECT * FROM Recordings
            WHERE Path IS NULL AND Refusals < $max AND NOT IsRemoved AND NOT IsHidden
            ORDER BY Attempts, BeginTime DESC
            """,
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

    /// <summary>All known recordings, newest first, downloaded or not.</summary>
    public IReadOnlyList<StoredRecording> GetRecordings(MediaType media)
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection,
            "SELECT * FROM Recordings WHERE Media = $media ORDER BY BeginTime DESC",
            ("$media", (int)media));
        using var reader = command.ExecuteReader();
        var recordings = new List<StoredRecording>();
        var path = reader.GetOrdinal("Path");

        while (reader.Read())
        {
            recordings.Add(new StoredRecording(
                ReadRecording(reader),
                reader.IsDBNull(path) ? null : Path.Combine(_folder, reader.GetString(path)),
                reader.GetBoolean(reader.GetOrdinal("IsFavorite")),
                reader.GetBoolean(reader.GetOrdinal("IsHidden"))));
        }

        return recordings;
    }

    /// <summary>One recording by its name on the camera, or null when it is unknown.</summary>
    public StoredRecording? Find(string fileName)
    {
        using var connection = Open();
        using var command = CreateCommand(
            connection, "SELECT * FROM Recordings WHERE FileName = $fileName", ("$fileName", fileName));
        using var reader = command.ExecuteReader();

        if (!reader.Read())
        {
            return null;
        }

        var path = reader.GetOrdinal("Path");

        return new StoredRecording(
            ReadRecording(reader),
            reader.IsDBNull(path) ? null : Path.Combine(_folder, reader.GetString(path)),
            reader.GetBoolean(reader.GetOrdinal("IsFavorite")),
            reader.GetBoolean(reader.GetOrdinal("IsHidden")));
    }

    /// <summary>Takes the photo or video out of a downloaded file and stores it.</summary>
    public StoredRecording Save(Recording recording, byte[] file)
    {
        var path = RelativePath(recording);

        if (recording.Media == MediaType.Photo)
        {
            WriteFile(path, MediaParser.ExtractPhoto(file)
                ?? throw new CameraProtocolException("The file does not contain a photo."));
        }
        else
        {
            var blocks = MediaParser.ParseVideo(file).Blocks;

            if (blocks.All(block => block.Kind == BlockKind.Audio))
            {
                throw new CameraProtocolException("The file does not contain a video.");
            }

            WriteFile(path, AviWriter.Write(blocks, recording.EndTime - recording.BeginTime));
        }

        Execute(
            "UPDATE Recordings SET Path = $path, IsRemoved = 0 WHERE FileName = $fileName",
            ("$path", path), ("$fileName", recording.FileName));

        return new StoredRecording(recording, Path.Combine(_folder, path), IsFavorite: false);
    }

    /// <summary>
    /// Remembers that the user removed the file from this computer.
    /// It can be downloaded again, but only when the user asks for it.
    /// </summary>
    public void MarkRemoved(Recording recording)
    {
        Execute("UPDATE Recordings SET Path = NULL, IsRemoved = 1 WHERE FileName = $fileName", ("$fileName", recording.FileName));
        var thumbnail = ThumbnailPath(recording);

        if (File.Exists(thumbnail))
        {
            File.Delete(thumbnail);
        }
    }

    /// <summary>Where the small image of a video is kept, because making it takes a while.</summary>
    public string ThumbnailPath(Recording recording) =>
        Path.Combine(_folder, "thumbnails", Path.ChangeExtension(RelativePath(recording), "jpg"));

    public void SetFavorite(Recording recording, bool isFavorite) =>
        Execute(
            "UPDATE Recordings SET IsFavorite = $favorite WHERE FileName = $fileName",
            ("$favorite", isFavorite), ("$fileName", recording.FileName));

    /// <summary>
    /// Moves a recording to the end of the queue. Only a refusal counts towards <see cref="MaxRefusals"/>:
    /// when the camera falls asleep, that says nothing about the file.
    /// </summary>
    public void MarkFailed(Recording recording, bool isRefusal) =>
        Execute(
            "UPDATE Recordings SET Attempts = Attempts + 1, Refusals = Refusals + $refusal WHERE FileName = $fileName",
            ("$refusal", isRefusal ? 1 : 0), ("$fileName", recording.FileName));

    /// <summary>A hidden recording stays in the database, so it does not come back when the list is updated.</summary>
    public void SetHidden(Recording recording, bool isHidden) =>
        Execute(
            "UPDATE Recordings SET IsHidden = $hidden WHERE FileName = $fileName",
            ("$hidden", isHidden), ("$fileName", recording.FileName));

    private static int Priority(Recording recording) =>
        recording.Media == MediaType.Photo ? 0 : recording.Trigger == RecordingTrigger.Motion ? 1 : 2;

    // The name on the camera is only used through a hash: it is unique, but may hold characters that a path cannot.
    private static string RelativePath(Recording recording)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recording.FileName)))[..8];
        var (folder, extension) = recording.Media == MediaType.Photo ? ("photos", "jpg") : ("videos", "avi");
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

        // The server reaches the database from several requests at once; wait briefly instead of failing on a lock.
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA busy_timeout = 5000";
        command.ExecuteNonQuery();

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
