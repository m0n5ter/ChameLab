namespace ChameLab.Plugins;

// Definite-length BER objects used by ICAO 9303. Keep the original encoding for MAC verification.
internal readonly record struct EmrtdTlv(int Tag, ReadOnlyMemory<byte> Value)
{
    public static int Header(ReadOnlySpan<byte> bytes, out int tag, out int length)
    {
        if (bytes.Length < 2) throw Invalid();
        tag = bytes[0];
        var index = 1;
        if ((tag & 31) == 31)
        {
            if ((bytes[1] & 128) != 0 || bytes.Length < 3) throw Invalid();
            tag = tag << 8 | bytes[index++];
        }
        length = bytes[index++];
        if (length < 128) return index;
        var count = length & 127;
        if (count is 0 or > 3 || count > bytes.Length - index) throw Invalid();
        length = 0;
        for (var i = 0; i < count; i++) length = length << 8 | bytes[index++];
        return index;
    }

    public static EmrtdTlv Take(ref ReadOnlyMemory<byte> bytes)
    {
        var header = Header(bytes.Span, out var tag, out var length);
        if (length > bytes.Length - header) throw Invalid();
        var value = bytes.Slice(header, length);
        bytes = bytes[(header + length)..];
        return new(tag, value);
    }

    public static EmrtdTlv Parse(ReadOnlyMemory<byte> bytes, int tag)
    {
        var result = Take(ref bytes);
        if (result.Tag != tag || !bytes.IsEmpty) throw Invalid();
        return result;
    }

    public EmrtdTlv Child(int tag)
    {
        var rest = Value;
        while (!rest.IsEmpty)
        {
            var child = Take(ref rest);
            if (child.Tag == tag) return child;
        }
        throw Invalid();
    }

    public static byte[] Encode(int tag, byte[] value)
    {
        if (value.Length > 255) throw Invalid();
        var header = new List<byte>(4);
        if (tag > 255) header.Add((byte)(tag >> 8));
        header.Add((byte)tag);
        if (value.Length >= 128) header.Add(0x81);
        header.Add((byte)value.Length);
        return [.. header, .. value];
    }

    public static InvalidDataException Invalid() => new("Invalid eMRTD data format.");
}
