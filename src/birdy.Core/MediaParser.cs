using System.Buffers.Binary;

namespace birdy.Core;

public enum BlockKind
{
    KeyFrame,
    DeltaFrame,
    Audio,
}

/// <summary>One H.265 image, or a piece of G.711 A-law sound (8000 Hz, mono).</summary>
public sealed record MediaBlock(BlockKind Kind, byte[] Data);

/// <summary>
/// The parts of a downloaded video, in the order of the file.
/// SkippedBytes counts what was not recognised. The camera pads a file with up to 1 kB of 0xFF, which counts too.
/// </summary>
public sealed record VideoContent(IReadOnlyList<MediaBlock> Blocks, int SkippedBytes);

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
        var blocks = new List<MediaBlock>();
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

            if (type != Information)
            {
                var kind = type switch
                {
                    Audio => BlockKind.Audio,
                    DeltaFrame => BlockKind.DeltaFrame,
                    _ => BlockKind.KeyFrame,
                };
                blocks.Add(new MediaBlock(kind, rest.Slice(headerLength, (int)length).ToArray()));
            }

            position += headerLength + (int)length;
        }

        return new VideoContent(blocks, skippedBytes);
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
