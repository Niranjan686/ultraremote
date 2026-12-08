using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace UltraRemote.Core.Media;

/// <summary>
/// Encodes and decodes screen frame packets with changed-region tile metadata.
/// Binary format:
/// [1 byte magic=0x55][1 byte flags (bit0=keyframe)][2 bytes monitorIdx][4 bytes screenW][4 bytes screenH]
/// [2 bytes tileCount]
/// Repeated tileCount times:
///   [2 bytes x][2 bytes y][2 bytes w][2 bytes h][4 bytes payloadLen][payloadBytes...]
/// </summary>
public static class TileDeltaCodec
{
    public const byte Magic = 0x55;
    public const int HeaderSize = 14;
    public const int TileHeaderSize = 12;

    public readonly record struct FrameTile(
        ushort X,
        ushort Y,
        ushort Width,
        ushort Height,
        ReadOnlyMemory<byte> EncodedJpeg);

    public readonly record struct DecodedTile(
        int X,
        int Y,
        int Width,
        int Height,
        byte[] Payload);

    public readonly record struct DecodedFrame(
        bool IsKeyframe,
        int MonitorIndex,
        int ScreenWidth,
        int ScreenHeight,
        List<DecodedTile> Tiles);

    public static ulong HashBgraRegion(
        ReadOnlySpan<byte> bgraBuffer,
        int stride,
        int x,
        int y,
        int width,
        int height)
    {
        const ulong fnvOffset = 14695981039346656037UL;
        const ulong fnvPrime = 1099511628211UL;

        ulong hash = fnvOffset;
        int rowBytes = width * 4;

        for (int row = 0; row < height; row += 2)
        {
            int offset = (y + row) * stride + (x * 4);
            if (offset + rowBytes > bgraBuffer.Length)
            {
                break;
            }

            var ulongSpan = MemoryMarshal.Cast<byte, ulong>(bgraBuffer.Slice(offset, rowBytes));
            for (int i = 0; i < ulongSpan.Length; i++)
            {
                hash ^= ulongSpan[i];
                hash *= fnvPrime;
            }
        }

        return hash;
    }

    public static byte[] PackFrame(
        bool isKeyframe,
        int monitorIndex,
        int screenWidth,
        int screenHeight,
        IReadOnlyList<FrameTile> tiles)
    {
        int totalSize = HeaderSize;
        for (int i = 0; i < tiles.Count; i++)
        {
            totalSize += TileHeaderSize + tiles[i].EncodedJpeg.Length;
        }

        var packet = new byte[totalSize];
        var span = packet.AsSpan();

        span[0] = Magic;
        span[1] = isKeyframe ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(2, 2), (ushort)monitorIndex);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), screenWidth);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(8, 4), screenHeight);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(12, 2), (ushort)tiles.Count);

        int cursor = HeaderSize;
        for (int i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor, 2), tile.X);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 2, 2), tile.Y);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 4, 2), tile.Width);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(cursor + 6, 2), tile.Height);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(cursor + 8, 4), tile.EncodedJpeg.Length);
            cursor += TileHeaderSize;

            tile.EncodedJpeg.Span.CopyTo(span.Slice(cursor, tile.EncodedJpeg.Length));
            cursor += tile.EncodedJpeg.Length;
        }

        return packet;
    }

    public static bool TryUnpackFrame(ReadOnlySpan<byte> packet, out DecodedFrame frame)
    {
        frame = default;
        if (packet.Length < HeaderSize || packet[0] != Magic)
        {
            return false;
        }

        bool isKeyframe = (packet[1] & 1) != 0;
        int monitorIndex = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(2, 2));
        int screenW = BinaryPrimitives.ReadInt32LittleEndian(packet.Slice(4, 4));
        int screenH = BinaryPrimitives.ReadInt32LittleEndian(packet.Slice(8, 4));
        int tileCount = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(12, 2));

        var tiles = new List<DecodedTile>(tileCount);
        int cursor = HeaderSize;

        for (int i = 0; i < tileCount; i++)
        {
            if (cursor + TileHeaderSize > packet.Length)
            {
                return false;
            }

            int x = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(cursor, 2));
            int y = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(cursor + 2, 2));
            int w = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(cursor + 4, 2));
            int h = BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(cursor + 6, 2));
            int len = BinaryPrimitives.ReadInt32LittleEndian(packet.Slice(cursor + 8, 4));
            cursor += TileHeaderSize;

            if (len < 0 || cursor + len > packet.Length)
            {
                return false;
            }

            var payload = packet.Slice(cursor, len).ToArray();
            cursor += len;
            tiles.Add(new DecodedTile(x, y, w, h, payload));
        }

        frame = new DecodedFrame(isKeyframe, monitorIndex, screenW, screenH, tiles);
        return true;
    }
}
