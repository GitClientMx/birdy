using System.Buffers.Binary;

namespace birdy.Core;

/// <summary>One DVRIP message: a header of 20 bytes (little-endian) and a body.</summary>
public sealed record DvripPacket(uint SessionId, uint Sequence, ushort MessageId, byte[] Body)
{
    public const int HeaderLength = 20;
    private const int MaxBodyLength = 20_000_000;

    public byte[] ToBytes()
    {
        var bytes = new byte[HeaderLength + Body.Length];
        bytes[0] = 0xFF;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), SessionId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8), Sequence);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(14), MessageId);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16), (uint)Body.Length);
        Body.CopyTo(bytes, HeaderLength);

        return bytes;
    }

    public static async Task<DvripPacket> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16));

        if (header[0] != 0xFF || length > MaxBodyLength)
        {
            throw new CameraProtocolException("The camera sent an unexpected header.");
        }

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken);

        return new DvripPacket(
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8)),
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(14)),
            body);
    }
}
