using System.Buffers.Binary;
using System.Text;
using birdy.Core;

namespace birdy.Tests;

public class AviWriterTests
{
    private static readonly MediaBlock[] Blocks =
    [
        new(BlockKind.KeyFrame, [1, 2, 3]),
        new(BlockKind.Audio, new byte[8000]),
        new(BlockKind.DeltaFrame, [4, 5]),
    ];

    [Fact]
    public void IndexPointsToEveryBlock()
    {
        var file = AviWriter.Write(Blocks, TimeSpan.FromSeconds(1));
        var movi = Find(file, "movi");
        var index = Find(file, "idx1") + 8;

        Assert.Equal(file.Length - 8, Number(file, 4));

        for (var i = 0; i < Blocks.Length; i++)
        {
            var entry = index + 16 * i;
            var position = movi + Number(file, entry + 8);

            Assert.Equal(file[entry..(entry + 4)], file[position..(position + 4)]);
            Assert.Equal(Blocks[i].Data.Length, Number(file, position + 4));
            Assert.Equal(Blocks[i].Data, file[(position + 8)..(position + 8 + Blocks[i].Data.Length)]);
        }

        Assert.Equal([0x10, 0x10, 0], Enumerable.Range(0, 3).Select(i => Number(file, index + 16 * i + 4)));
    }

    [Theory]
    [InlineData(2, 2000)] // One second of sound: two frames per second.
    [InlineData(10, 200)] // The sound is much too short, so the time of the camera counts.
    public void TakesTheFrameRateFromTheSoundWhenItIsPlausible(int recordedSeconds, int expectedRate)
    {
        var file = AviWriter.Write(Blocks, TimeSpan.FromSeconds(recordedSeconds));
        var header = Find(file, "strh") + 8;

        Assert.Equal((1000, expectedRate), (Number(file, header + 20), Number(file, header + 24)));
    }

    private static int Find(byte[] file, string tag) => file.AsSpan().IndexOf(Encoding.ASCII.GetBytes(tag));

    private static int Number(byte[] file, int position) => BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(position));
}
