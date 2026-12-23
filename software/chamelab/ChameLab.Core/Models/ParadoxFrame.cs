using System;

namespace ChameLab.Models;

/// <summary>Raw 96-bit Paradox frame (FSK2a RF/50), as stored and replayed by the firmware.</summary>
public static class ParadoxFrame
{
    public const int Length = 12;
    public const uint T55xxConfig = 0x00107060;

    public static byte[] Encode(byte facility, ushort card)
    {
        var payload = ((ulong)facility << 26) | ((ulong)card << 10) | 3;
        var frame = Pack(payload);
        return Pack(payload | ((ulong)Checksum(frame) << 2));
    }

    public static bool TryDecode(ReadOnlySpan<byte> frame, out byte facility, out ushort card)
    {
        facility = 0;
        card = 0;
        if (frame.Length != Length || frame[0] != 0x0F || (frame[^1] & 15) != 0x0A) return false;
        var payload = 0UL;
        for (var i = 1; i < frame.Length; i++)
        {
            for (var shift = 6; shift >= 0; shift -= 2)
            {
                var pair = (frame[i] >> shift) & 3;
                if (pair is not (1 or 2)) return false;
                payload = (payload << 1) | (pair == 2 ? 1UL : 0UL);
            }
        }
        if ((byte)(payload >> 2) != Checksum(frame)) return false;
        facility = (byte)(payload >> 26);
        card = (ushort)(payload >> 10);
        return true;
    }

    private static byte[] Pack(ulong payload)
    {
        var frame = new byte[Length];
        frame[0] = 0x0F;
        for (var i = Length - 1; i > 0; i--)
        {
            for (var shift = 0; shift <= 6; shift += 2)
            {
                frame[i] |= (byte)(((payload & 1) != 0 ? 2 : 1) << shift);
                payload >>= 1;
            }
        }
        return frame;
    }

    // Align the 68 Manchester bits before the checksum with a leading zero nibble.
    // CRC-8/Maxim, followed by the Paradox xor-out value 0x06.
    private static byte Checksum(ReadOnlySpan<byte> frame)
    {
        var crc = 0;
        for (var i = 1; i <= 9; i++)
        {
            crc ^= (i == 1 ? 0 : (frame[i - 1] << 4) & 255) | (frame[i] >> 4);
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0x8C : 0);
        }
        return (byte)(crc ^ 6);
    }
}
