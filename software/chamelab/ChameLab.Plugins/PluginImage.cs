using System.Buffers.Binary;

namespace ChameLab.Plugins;

public static class PluginImage
{
    public const int MaxBytes = 1024 * 1024;

    public static (int Width, int Height, bool Jpeg2000) Validate(ReadOnlySpan<byte> data)
    {
        if (data.Length is 0 or > MaxBytes) throw Invalid();
        if (data.Length >= 33 && data[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })
            && data[8..16].SequenceEqual("\0\0\0\rIHDR"u8))
            return Dimensions(Read32(data[16..]), Read32(data[20..]));
        if (data.StartsWith(new byte[] { 0xff, 0xd8 })) return JpegSize(data[2..]);
        if (data.StartsWith("\0\0\0\x0c"u8) && data[4..8].SequenceEqual("jP  "u8))
        {
            while (data.Length >= 8)
            {
                var length = Read32(data);
                if (length == 0) length = data.Length;
                if (length < 8 || length > data.Length) throw Invalid();
                if (data[4..8].SequenceEqual("jp2c"u8))
                    return CodestreamSize(data[8..length]);
                data = data[length..];
            }
            throw Invalid();
        }
        return CodestreamSize(data);
    }

    private static (int, int, bool) JpegSize(ReadOnlySpan<byte> data)
    {
        while (data.Length >= 4 && data[0] == 0xff)
        {
            if (data[1] == 0xff)
            {
                data = data[1..];
                continue;
            }
            var length = BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
            if (length < 2 || length > data.Length - 2 || data[1] is 0xda or 0xd9) break;
            if (data[1] is 0xc0 or 0xc1 or 0xc2 && length >= 8)
                return Dimensions(BinaryPrimitives.ReadUInt16BigEndian(data[7..]), BinaryPrimitives.ReadUInt16BigEndian(data[5..]));
            data = data[(length + 2)..];
        }
        throw Invalid();
    }

    private static (int, int, bool) CodestreamSize(ReadOnlySpan<byte> data)
    {
        // SIZ describes the actual allocation, including the tile grid and component count.
        if (data.Length < 45 || !data[..4].SequenceEqual(new byte[] { 0xff, 0x4f, 0xff, 0x51 })) throw Invalid();
        var width = Read32(data[8..]);
        var height = Read32(data[12..]);
        var tileWidth = Read32(data[24..]);
        var tileHeight = Read32(data[28..]);
        var components = BinaryPrimitives.ReadUInt16BigEndian(data[40..]);
        if (components is not (1 or 3) || data.Length < 42 + 3 * components
            || Read32(data[16..]) != 0 || Read32(data[20..]) != 0 || Read32(data[32..]) != 0 || Read32(data[36..]) != 0
            || tileWidth < 1 || tileHeight < 1 || tileWidth > 4096 || tileHeight > 4096
            || (long)tileWidth * tileHeight > 4_194_304) throw Invalid();
        for (var i = 0; i < components; i++)
            if (data[42 + 3 * i] != 7 || data[43 + 3 * i] == 0 || data[44 + 3 * i] == 0) throw Invalid();
        Dimensions(width, height);
        if ((width + tileWidth - 1) / tileWidth * ((height + tileHeight - 1) / tileHeight) > 256) throw Invalid();
        return (width, height, true);
    }

    private static int Read32(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadInt32BigEndian(data);

    private static (int, int, bool) Dimensions(int width, int height)
    {
        if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > 4_194_304) throw Invalid();
        return (width, height, false);
    }

    private static FormatException Invalid() => new("Expected a PNG, JPEG, or JPEG 2000 image up to 1 MiB and 4 megapixels.");
}
