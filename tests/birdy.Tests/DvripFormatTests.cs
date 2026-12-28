using birdy.Core;

namespace birdy.Tests;

public class DvripFormatTests
{
    [Fact]
    public void HashesAnEmptyPasswordLikeOtherDvripClients()
    {
        Assert.Equal("tlJwpbo6", DvripHash.Compute(""));
    }

    [Fact]
    public async Task WritesTheHeaderInTheDocumentedLayout()
    {
        var bytes = new DvripPacket(7, 2, 1440, [0x7B, 0x7D, 0x0A, 0x00]).ToBytes();

        Assert.Equal(
            [0xFF, 0, 0, 0, 7, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0xA0, 0x05, 4, 0, 0, 0, 0x7B, 0x7D, 0x0A, 0x00],
            bytes);

        var packet = await DvripPacket.ReadAsync(new MemoryStream(bytes));
        Assert.Equal((7u, 2u, (ushort)1440), (packet.SessionId, packet.Sequence, packet.MessageId));
        Assert.Equal([0x7B, 0x7D, 0x0A, 0x00], packet.Body);
    }

    [Fact]
    public async Task RejectsAnUnknownHeader()
    {
        await Assert.ThrowsAsync<CameraProtocolException>(() => DvripPacket.ReadAsync(new MemoryStream(new byte[20])));
    }

    [Theory]
    [InlineData("/idea0/2026-12-26/001/15.51.05-15.51.13[M][@d7e][0].h264", RecordingTrigger.Motion)]
    [InlineData("/idea0/2026-12-26/001/15.51.05-15.51.13[R][@d7e][0].h264", RecordingTrigger.LiveView)]
    [InlineData("/idea0/2026-12-26/001/15.51.05-15.51.13[H][@d7e][0].h264", RecordingTrigger.Other)]
    public void ReadsTheTriggerFromTheFileName(string fileName, RecordingTrigger expected)
    {
        Assert.Equal(expected, new Recording(fileName, MediaType.Video, default, default, 1).Trigger);
    }
}
