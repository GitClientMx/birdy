namespace birdy.Core;

public enum MediaType
{
    Video,
    Photo,
}

public enum RecordingTrigger
{
    Other,

    /// <summary>[M] in the file name.</summary>
    Motion,

    /// <summary>[R] in the file name: recorded while someone watched the live view.</summary>
    LiveView,
}

/// <summary>A file on the SD card. Times are in the local time of the camera.</summary>
public sealed record Recording(string FileName, MediaType Media, DateTime BeginTime, DateTime EndTime, int SizeInKilobytes)
{
    public RecordingTrigger Trigger =>
        FileName.Contains("[M]", StringComparison.Ordinal) ? RecordingTrigger.Motion
        : FileName.Contains("[R]", StringComparison.Ordinal) ? RecordingTrigger.LiveView
        : RecordingTrigger.Other;
}
