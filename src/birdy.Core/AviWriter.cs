using System.Text;

namespace birdy.Core;

/// <summary>
/// Puts the H.265 images and A-law sound of the camera in an AVI file without converting them.
/// The bare streams hold no timing, so a player could not show the time, seek or keep the sound in step.
/// </summary>
public static class AviWriter
{
    private const int AudioRate = 8000;
    private const int KeyFrameFlag = 0x10;

    /// <param name="recordedDuration">The duration according to the camera, in whole seconds.</param>
    public static byte[] Write(IReadOnlyList<MediaBlock> blocks, TimeSpan recordedDuration)
    {
        var frameCount = blocks.Count(block => block.Kind != BlockKind.Audio);
        var audioLength = blocks.Where(block => block.Kind == BlockKind.Audio).Sum(block => block.Data.Length);
        var frameRate = frameCount / Duration(audioLength, recordedDuration).TotalSeconds;

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII);

        var riff = BeginChunk(writer, "RIFF", "AVI ");
        var header = BeginChunk(writer, "LIST", "hdrl");
        WriteMainHeader(writer, frameRate, frameCount, audioLength > 0 ? 2 : 1);
        WriteVideoHeader(writer, frameRate, frameCount);

        if (audioLength > 0)
        {
            WriteAudioHeader(writer, audioLength);
        }

        EndChunk(writer, header);
        WriteBlocks(writer, blocks);
        EndChunk(writer, riff);

        return stream.ToArray();
    }

    // The sound is the better clock, because the camera gives the times in whole seconds.
    // When the two differ a lot, sound is missing and the times of the camera are safer.
    private static TimeSpan Duration(int audioLength, TimeSpan recorded)
    {
        var audio = TimeSpan.FromSeconds((double)audioLength / AudioRate);
        var duration = audioLength > 0 && (audio - recorded).Duration() <= TimeSpan.FromSeconds(2) ? audio : recorded;

        return duration > TimeSpan.Zero ? duration : TimeSpan.FromSeconds(1);
    }

    private static void WriteMainHeader(BinaryWriter writer, double frameRate, int frameCount, int streamCount)
    {
        var chunk = BeginChunk(writer, "avih");
        writer.Write((int)(1_000_000 / frameRate));
        WriteZeros(writer, 2);
        writer.Write(0x110); // Has an index, and is interleaved.
        writer.Write(frameCount);
        writer.Write(0);
        writer.Write(streamCount);
        WriteZeros(writer, 7); // Buffer size, width and height (the video holds these itself) and reserved.
        EndChunk(writer, chunk);
    }

    private static void WriteVideoHeader(BinaryWriter writer, double frameRate, int frameCount)
    {
        var list = BeginChunk(writer, "LIST", "strl");
        WriteStreamHeader(writer, "vids", "HEVC", 1000, (int)Math.Round(frameRate * 1000), frameCount, 0);
        var format = BeginChunk(writer, "strf");
        writer.Write(40);
        WriteZeros(writer, 2);
        writer.Write((short)1);
        writer.Write((short)24);
        WriteTag(writer, "HEVC");
        WriteZeros(writer, 5);
        EndChunk(writer, format);
        EndChunk(writer, list);
    }

    private static void WriteAudioHeader(BinaryWriter writer, int audioLength)
    {
        var list = BeginChunk(writer, "LIST", "strl");
        WriteStreamHeader(writer, "auds", "\0\0\0\0", 1, AudioRate, audioLength, 1);
        var format = BeginChunk(writer, "strf");
        writer.Write((short)6); // A-law
        writer.Write((short)1);
        writer.Write(AudioRate);
        writer.Write(AudioRate);
        writer.Write((short)1);
        writer.Write((short)8);
        writer.Write((short)0);
        EndChunk(writer, format);
        EndChunk(writer, list);
    }

    private static void WriteStreamHeader(
        BinaryWriter writer, string type, string codec, int scale, int rate, int length, int sampleSize)
    {
        var chunk = BeginChunk(writer, "strh");
        WriteTag(writer, type);
        WriteTag(writer, codec);
        WriteZeros(writer, 3);
        writer.Write(scale);
        writer.Write(rate);
        writer.Write(0);
        writer.Write(length);
        writer.Write(0);
        writer.Write(-1);
        writer.Write(sampleSize);
        WriteZeros(writer, 2);
        EndChunk(writer, chunk);
    }

    private static void WriteBlocks(BinaryWriter writer, IReadOnlyList<MediaBlock> blocks)
    {
        var list = BeginChunk(writer, "LIST", "movi");
        var listContent = list + 4; // The offsets in the index count from the word "movi".
        var offsets = new List<int>(blocks.Count);

        foreach (var block in blocks)
        {
            offsets.Add((int)(writer.BaseStream.Position - listContent));
            var chunk = BeginChunk(writer, Tag(block));
            writer.Write(block.Data);
            EndChunk(writer, chunk);
        }

        EndChunk(writer, list);
        var index = BeginChunk(writer, "idx1");

        foreach (var (block, offset) in blocks.Zip(offsets))
        {
            WriteTag(writer, Tag(block));
            writer.Write(block.Kind == BlockKind.DeltaFrame ? 0 : KeyFrameFlag);
            writer.Write(offset);
            writer.Write(block.Data.Length);
        }

        EndChunk(writer, index);
    }

    private static string Tag(MediaBlock block) => block.Kind == BlockKind.Audio ? "01wb" : "00dc";

    /// <summary>Returns the position of the length, which <see cref="EndChunk"/> fills in.</summary>
    private static long BeginChunk(BinaryWriter writer, string tag, string? listType = null)
    {
        WriteTag(writer, tag);
        writer.Flush();
        var position = writer.BaseStream.Position;
        writer.Write(0);

        if (listType is not null)
        {
            WriteTag(writer, listType);
        }

        return position;
    }

    private static void EndChunk(BinaryWriter writer, long position)
    {
        writer.Flush();
        var end = writer.BaseStream.Position;
        writer.BaseStream.Position = position;
        writer.Write((int)(end - position - 4));
        writer.Flush();
        writer.BaseStream.Position = end;

        // Chunks begin at an even position.
        if (end % 2 != 0)
        {
            writer.Write((byte)0);
        }
    }

    private static void WriteTag(BinaryWriter writer, string tag) => writer.Write(Encoding.ASCII.GetBytes(tag));

    private static void WriteZeros(BinaryWriter writer, int count)
    {
        for (var i = 0; i < count; i++)
        {
            writer.Write(0);
        }
    }
}
