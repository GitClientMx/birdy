namespace birdy.Core;

/// <summary>What the server tells the app about one recording. The app never sees the file path on the server.</summary>
public sealed record RecordingDto(
    string FileName,
    MediaType Media,
    DateTime BeginTime,
    DateTime EndTime,
    int SizeInKilobytes,
    RecordingTrigger Trigger,
    bool IsDownloaded,
    bool IsFavorite,
    bool IsHidden)
{
    public static RecordingDto From(StoredRecording stored) => new(
        stored.Recording.FileName,
        stored.Recording.Media,
        stored.Recording.BeginTime,
        stored.Recording.EndTime,
        stored.Recording.SizeInKilobytes,
        stored.Recording.Trigger,
        stored.Path is not null,
        stored.IsFavorite,
        stored.IsHidden);
}

/// <summary>What the server is doing now, for the status line in the app.</summary>
public sealed record StatusDto(string State, int Completed, int Total, int Percent, int OnCamera);

/// <summary>Turns a favorite or hidden flag on or off.</summary>
public sealed record ToggleRequest(string FileName, bool Value);

/// <summary>Names one recording, for removing or downloading it.</summary>
public sealed record NameRequest(string FileName);
