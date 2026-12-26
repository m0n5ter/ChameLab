using System;
using System.Buffers.Binary;
using System.Numerics;
using ChameLab.Localization;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>
/// Validates LF card IDs against the preamble, framing, parity, checksum, and field-range
/// rules enforced by the firmware's LF readers, emulators, and T55xx writers.
/// </summary>
public static class LfIdValidator
{
    private static ReadOnlySpan<byte> IndalaPreamble => [0xA0, 0x00, 0x00, 0x00];
    private static ReadOnlySpan<byte> IdteckPreamble => [0x49, 0x44, 0x54, 0x4B];
    private static ReadOnlySpan<byte> PyramidPreamble => [0x00, 0x01, 0x01];

    private readonly record struct HidFormatLimits(string Name, uint MaxFc, ulong MaxCn, byte MaxIl, ushort MaxOem);

    /// <summary>
    /// Validates both byte length and protocol-specific content rules.
    /// Returns a localized user-facing error message when invalid, or <c>null</c> when valid.
    /// </summary>
    public static string? Validate(TagSpecificType type, ReadOnlySpan<byte> id)
    {
        var len = type.LfIdLength();
        if (len > 0 && id.Length != len)
            return string.Format(Strings.Cards_IdLength, type.DisplayName(), len);
        return ValidateContent(type, id);
    }

    /// <summary>
    /// Validates protocol-specific content rules for an LF ID whose length already matches
    /// <see cref="CardTags.LfIdLength"/>.
    /// </summary>
    public static string? ValidateContent(TagSpecificType type, ReadOnlySpan<byte> id)
    {
        var len = type.LfIdLength();
        if (len == 0 || id.Length != len) return null;

        return type switch
        {
            TagSpecificType.Indala => ValidateIndala(id),
            TagSpecificType.Idteck => ValidateIdteck(id),
            TagSpecificType.Jablotron => ValidateJablotron(id),
            TagSpecificType.Pac => ValidatePac(id),
            TagSpecificType.Em410xElectra => ValidateElectra(id),
            TagSpecificType.FarpointePyramid => PyramidFrame.TryValidate(id) ? null : Strings.Cards_LfInvalidPyramid,
            TagSpecificType.Paradox => ParadoxFrame.TryDecode(id, out _, out _) ? null : Strings.Cards_LfInvalidParadox,
            TagSpecificType.HidProx => ValidateHidProx(id),
            TagSpecificType.IoProx => ValidateIoProx(id),
            _ => null,
        };
    }

    /// <summary>
    /// Live validation for an ID being typed in the UI: flags invalid prefixes or byte values
    /// immediately, and runs full-frame validation once the expected length is entered.
    /// Empty input returns <c>null</c>; incomplete length is already indicated by the hex box.
    /// </summary>
    public static string? ValidateInput(TagSpecificType type, ReadOnlySpan<byte> id)
    {
        if (id.IsEmpty) return null;

        var len = type.LfIdLength();
        if (len > 0 && id.Length == len)
            return ValidateContent(type, id);

        return type switch
        {
            TagSpecificType.Indala => HasPrefix(id, IndalaPreamble) ? null : Strings.Cards_LfInvalidIndala,
            TagSpecificType.Idteck => HasPrefix(id, IdteckPreamble) ? null : Strings.Cards_LfInvalidIdteck,
            TagSpecificType.Jablotron => (id[0] & 0x80) == 0 ? null : Strings.Cards_LfInvalidJablotron,
            TagSpecificType.Pac => ValidatePac(id),
            TagSpecificType.HidProx => TryGetHidFormat(id[0], out _) ? null : string.Format(Strings.Cards_LfUnsupportedHidFormat, id[0]),
            TagSpecificType.FarpointePyramid => HasPrefix(id, PyramidPreamble) ? null : Strings.Cards_LfInvalidPyramid,
            TagSpecificType.Paradox => id[0] == 0x0F ? null : Strings.Cards_LfInvalidParadox,
            _ => null,
        };
    }

    private static bool HasPrefix(ReadOnlySpan<byte> id, ReadOnlySpan<byte> prefix)
    {
        var check = Math.Min(id.Length, prefix.Length);
        return id[..check].SequenceEqual(prefix[..check]);
    }

    private static string? ValidateIndala(ReadOnlySpan<byte> id) =>
        id[..4].SequenceEqual(IndalaPreamble) ? null : Strings.Cards_LfInvalidIndala;

    private static string? ValidateIdteck(ReadOnlySpan<byte> id) =>
        id[..4].SequenceEqual(IdteckPreamble) ? null : Strings.Cards_LfInvalidIdteck;

    private static string? ValidateJablotron(ReadOnlySpan<byte> id) =>
        (id[0] & 0x80) == 0 ? null : Strings.Cards_LfInvalidJablotron;

    private static string? ValidatePac(ReadOnlySpan<byte> id)
    {
        foreach (var b in id)
            if (b > 0x7F) return Strings.Cards_LfInvalidPac;
        return null;
    }

    private static string? ValidateElectra(ReadOnlySpan<byte> id)
    {
        var extension = BinaryPrimitives.ReadUInt64BigEndian(id[5..]);
        return IsValidEm410xFrame(extension) ? Strings.Cards_LfInvalidElectra : null;
    }

    private static bool IsValidEm410xFrame(ulong raw)
    {
        // 9-bit all-ones header and 0 stop bit.
        if ((raw >> 55) != 0x1FF || (raw & 1) != 0) return false;
        uint columns = 0;
        for (var row = 0; row < 10; row++)
        {
            var group = (uint)(raw >> (50 - row * 5)) & 0x1F;
            if ((BitOperations.PopCount(group) & 1) != 0) return false;
            columns ^= group >> 1;
        }
        return columns == ((raw >> 1) & 0x0F);
    }

    private static string? ValidateHidProx(ReadOnlySpan<byte> id)
    {
        var formatId = id[0];
        if (!TryGetHidFormat(formatId, out var limits))
            return string.Format(Strings.Cards_LfUnsupportedHidFormat, formatId);

        var fc = BinaryPrimitives.ReadUInt32BigEndian(id[1..]);
        var cn = ((ulong)id[5] << 32) | BinaryPrimitives.ReadUInt32BigEndian(id[6..]);
        var il = id[10];
        var oem = BinaryPrimitives.ReadUInt16BigEndian(id[11..]);

        if (fc > limits.MaxFc)
            return string.Format(Strings.Cards_LfHidFieldRange, limits.Name, Strings.Lf_FacilityCode, limits.MaxFc);
        if (cn > limits.MaxCn)
            return string.Format(Strings.Cards_LfHidFieldRange, limits.Name, Strings.Lf_CardNumber, limits.MaxCn);
        if (il > limits.MaxIl)
            return string.Format(Strings.Cards_LfHidFieldRange, limits.Name, Strings.Lf_IssueLevel, limits.MaxIl);
        if (oem > limits.MaxOem)
            return string.Format(Strings.Cards_LfHidFieldRange, limits.Name, "OEM", limits.MaxOem);

        return null;
    }

    // Mirrors firmware/application/src/rfid/nfctag/lf/protocols/wiegand.c formats[] and pack_* bit masks.
    private static bool TryGetHidFormat(byte formatId, out HidFormatLimits limits)
    {
        switch (formatId)
        {
            case 1: limits = new("H10301", 0xFF, 0xFFFF, 0, 0); return true;
            case 2: limits = new("IND26", 0xFFF, 0xFFF, 0, 0); return true;
            case 3: limits = new("IND27", 0x1FFF, 0x3FFF, 0, 0); return true;
            case 4: limits = new("INDASC27", 0x1FFF, 0x3FFF, 0, 0); return true;
            case 5: limits = new("TECOM27", 0x7FF, 0xFFFF, 0, 0); return true;
            case 6: limits = new("W2804", 0xFF, 0x7FFF, 0, 0); return true;
            case 7: limits = new("IND29", 0x1FFF, 0xFFFF, 0, 0); return true;
            case 8: limits = new("ATSW30", 0xFFF, 0xFFFF, 0, 0); return true;
            case 9: limits = new("ADT31", 0xF, 0x7FFFFF, 0, 0); return true;
            case 10: limits = new("HCP32", 0, 0xFFFFFF, 0, 0); return true;
            case 11: limits = new("HPP32", 0xFFF, 0x7FFFF, 0, 0); return true;
            case 12: limits = new("KASTLE", 0xFF, 0xFFFF, 0x1F, 0); return true;
            case 13: limits = new("KANTECH", 0xFF, 0xFFFF, 0, 0); return true;
            case 14: limits = new("WIE32", 0xFFF, 0xFFFF, 0, 0); return true;
            case 15: limits = new("D10202", 0x7F, 0xFFFFFF, 0, 0); return true;
            case 16: limits = new("H10306", 0xFFFF, 0xFFFF, 0, 0); return true;
            case 17: limits = new("N10002", 0xFFFF, 0xFFFF, 0, 0); return true;
            case 18: limits = new("OPTUS34", 0x7FF, 0xFFFF, 0, 0); return true;
            case 19: limits = new("SMP34", 0x1FFF, 0xFFFF, 0x7, 0); return true;
            case 20: limits = new("BQT34", 0xFF, 0xFFFFFF, 0, 0); return true;
            case 21: limits = new("C1K35S", 0xFFF, 0xFFFFF, 0, 0); return true;
            case 22: limits = new("C15001", 0xFF, 0xFFFF, 0, 0x3FF); return true;
            case 23: limits = new("S12906", 0xFF, 0xFFFFFF, 0x3, 0); return true;
            case 24: limits = new("SIE36", 0x3FFFF, 0xFFFF, 0, 0); return true;
            case 25: limits = new("H10320", 0, 99999999, 0, 0); return true;
            case 26: limits = new("H10302", 0, 0x7FFFFFFFF, 0, 0); return true;
            case 27: limits = new("H10304", 0xFFFF, 0x7FFFF, 0, 0); return true;
            case 28: limits = new("P10004", 0x1FFF, 0x3FFFF, 0, 0x40); return true;
            case 29: limits = new("HGEN37", 0, 0xFFFFFFFF, 0, 0); return true;
            case 30: limits = new("MDI37", 0xF, 0x1FFFFFFF, 0, 0); return true;
            case 42: limits = new("ACTPHID", 0xFF, 0xFFFF, 0, 0x3FF); return true;
            default: limits = default; return false;
        }
    }

    private static string? ValidateIoProx(ReadOnlySpan<byte> id)
    {
        // Reserved trailing bytes [12..15] are always 00 in decoded ioProx IDs.
        if (id[12] != 0 || id[13] != 0 || id[14] != 0 || id[15] != 0)
            return Strings.Cards_LfInvalidIoProx;

        var raw = BinaryPrimitives.ReadUInt64BigEndian(id[4..]);
        if (MatchesIoProxFrame(id, raw) || MatchesIoProxFrame(id, ~raw))
            return null;

        return Strings.Cards_LfInvalidIoProx;
    }

    private static bool MatchesIoProxFrame(ReadOnlySpan<byte> id, ulong bits)
    {
        // 10-bit preamble: nine 0s followed by a 1 (bits 0..9).
        if ((bits >> 54) != 0x001) return false;

        // Separator and stop bits: bit 8 is 0 (verified above), bits 17, 26, 35, 44, 53, 62, 63 are 1.
        const ulong requiredOnesMask =
            (1UL << (63 - 17)) | (1UL << (63 - 26)) | (1UL << (63 - 35)) |
            (1UL << (63 - 44)) | (1UL << (63 - 53)) | (1UL << (63 - 62)) | (1UL << (63 - 63));
        if ((bits & requiredOnesMask) != requiredOnesMask) return false;

        var b1 = (byte)((bits >> 47) & 0xFF);
        var b2 = (byte)((bits >> 38) & 0xFF); // facility code
        var b3 = (byte)((bits >> 29) & 0xFF); // version
        var b4 = (byte)((bits >> 20) & 0xFF); // card number high
        var b5 = (byte)((bits >> 11) & 0xFF); // card number low
        var b6 = (byte)((bits >> 2) & 0xFF);  // checksum

        var checksum = (byte)(0xFF - (byte)(b1 + b2 + b3 + b4 + b5));
        if (b6 != checksum) return false;

        // Header bytes [0..3] must match the fields decoded from raw8 [4..11].
        return id[0] == b3 && id[1] == b2 && id[2] == b4 && id[3] == b5;
    }
}
