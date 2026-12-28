using System.Buffers.Binary;

namespace birdy.Core;

/// <summary>
/// The parts of a downloaded video: H.265 images and G.711 A-law sound (8000 Hz, mono).
/// SkippedBytes counts what was not recognised and is 0 for an undamaged file.
/// </summary>
public sealed record VideoContent(byte[] Video, byte[] Audio, int FrameCount, int SkippedBytes);

/// <summary>Takes the video, sound or photo out of a file as the camera stores it.</summary>
public static class MediaParser
{
    private const byte KeyFrame = 0xFC;
    private const byte KeyFrameAlternative = 0xFE; // Not seen on this camera, but known from the same family.
    private const byte DeltaFrame = 0xFD;
    private const byte Audio = 0xFA;
    private const byte Information = 0xF9;

    public static VideoContent ParseVideo(ReadOnlySpan<byte> file)
    {
        using var video = new MemoryStream();
        using var audio = new MemoryStream();
        var frameCount = 0;
        var skippedBytes = 0;
        var position = 0;

        while (position < file.Length)
        {
            var rest = file[position..];

            if (!TryReadHeader(rest, out var type, out var headerLength, out var length)
                || headerLength + length > rest.Length)
            {
                position++;
                skippedBytes++;
                continue;
            }

            var content = rest.Slice(headerLength, (int)length);

            if (type is KeyFrame or KeyFrameAlternative or DeltaFrame)
            {
                video.Write(content);
                frameCount++;
            }
            else if (type == Audio)
            {
                audio.Write(content);
            }

            position += headerLength + content.Length;
        }

        return new VideoContent(video.ToArray(), audio.ToArray(), frameCount, skippedBytes);
    }

    /// <summary>Returns the JPEG in the file, or null when there is none.</summary>
    public static byte[]? ExtractPhoto(ReadOnlySpan<byte> file)
    {
        var begin = file.IndexOf<byte>([0xFF, 0xD8, 0xFF]);
        var end = file.LastIndexOf<byte>([0xFF, 0xD9]);

        return begin < 0 || end < begin ? null : file[begin..(end + 2)].ToArray();
    }

    private static bool TryReadHeader(ReadOnlySpan<byte> data, out byte type, out int headerLength, out long length)
    {
        type = 0;
        headerLength = 8;
        length = 0;

        if (data.Length < headerLength || data[0] != 0 || data[1] != 0 || data[2] != 1)
        {
            return false;
        }

        type = data[3];

        switch (type)
        {
            case KeyFrame or KeyFrameAlternative when data.Length >= 16:
                headerLength = 16;
                length = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
                return true;
            case DeltaFrame:
                length = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
                return true;
            case Audio or Information:
                length = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
                return true;
            default:
                return false;
        }
    }
}
