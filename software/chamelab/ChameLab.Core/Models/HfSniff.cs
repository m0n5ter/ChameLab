using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ChameLab.Crypto;
using ChameLab.Protocol;
using ChameLab.Localization;

namespace ChameLab.Models;

public enum HfDirection { Reader, Card }

/// <summary>
/// One ISO14443-A frame of a capture, parity bits removed. <see cref="Bits"/> is under 8 for a short
/// frame (REQA, WUPA: 7 bits) and a multiple of 8 otherwise.
/// </summary>
public sealed record HfFrame(HfDirection Direction, int Bits, byte[] Data)
{
    /// <summary>Start in 13.56 MHz carrier periods, as in Proxmark3; null for legacy captures.</summary>
    public uint? Timestamp { get; init; }
    /// <summary>Duration in carrier periods; clamped to Proxmark3's 16-bit limit only on export.</summary>
    public uint? Duration { get; init; }
    /// <summary>Preserve original parity when a trace is loaded and saved, including encrypted parity.</summary>
    public byte[]? Parity { get; init; }
    public bool IsReader => Direction == HfDirection.Reader;
    public bool IsShort => Bits is > 0 and < 8;
    public string Hex => Convert.ToHexString(Data);

    /// <summary>Whether the last two bytes are the CRC_A of the rest; null for frames too short to carry one.</summary>
    public bool? CrcOk => Data.Length < 3 || IsShort ? null : HfSniff.CrcA(Data.AsSpan(0, Data.Length - 2)) ==
        (ushort)(Data[^2] | Data[^1] << 8);
}

/// <summary>A frame with what it means: the command or answer, or that it is encrypted.</summary>
public sealed record HfAnnotatedFrame(int Index, HfFrame Frame, string Label, bool IsEncrypted)
{
    /// <summary>Pause from the previous frame's end to this frame's start, in carrier periods.</summary>
    public long? Gap { get; init; }
    public bool HasTiming => Frame.Timestamp.HasValue;
    public string TimeText => Frame.Timestamp is { } start
        ? string.Format(Strings.Tools_FrameTime, start / 13560.0)
        : "";
    public string GapText => HasTiming && Gap is { } gap
        ? string.Format(Strings.Tools_FrameGap, gap / 13.56)
        : "";
    public string TimingText => HasTiming
        ? TimeText + (GapText.Length > 0 ? " · " + GapText : "")
        : "";
    public string SpacedHex => string.Join(' ', Frame.Data.Select(b => b.ToString("X2")));
}

/// <summary>
/// One MIFARE Classic authentication seen in full: the card nonce, the reader's encrypted nonce and answer,
/// and (when the card accepted the reader) its encrypted answer. Words are big-endian, as the frames carry them.
/// </summary>
public sealed record HfAuthExchange(uint Uid, int Block, MfKeyType KeyType, uint Nt, uint NrEnc, uint ArEnc, uint? AtEnc)
{
    public char KeyChar => KeyType == MfKeyType.A ? 'A' : 'B';
}

/// <summary>Authentications on the same card, block and key: two of them are what mfkey32 needs.</summary>
public sealed record HfAuthGroup(uint Uid, int Block, MfKeyType KeyType, IReadOnlyList<HfAuthExchange> Exchanges)
{
    public char KeyChar => KeyType == MfKeyType.A ? 'A' : 'B';
    public int Sector => MifareClassic.SectorOfBlock(Block);
}

/// <summary>What the capture tells about the card and the reader.</summary>
public sealed record HfSniffSummary(
    int ReaderFrames, int CardFrames, byte[]? Uid, byte[]? Atqa, byte? Sak, bool Rats,
    IReadOnlyList<string> Aids, IReadOnlyList<(int Block, MfKeyType KeyType)> Auths,
    bool Arqc, bool Tc, bool Halted);

/// <summary>
/// Decoding of an ISO14443-A capture (<c>HF14A_SNIFF</c>), after ChameleonUltraGUI's HF sniffing tool. The device
/// packs frames as <c>[bits:be16][bytes…]</c>, bit 15 set for its own (card) answers; frames of whole bytes carry
/// a parity bit after each byte (9 bits per byte, least significant bit first). Captures are also read from
/// and written to Proxmark3 <c>.trace</c> files.
/// </summary>
public static class HfSniff
{
    // ---- Chameleon buffer ----------------------------------------------

    public static List<HfFrame> ParseChameleon(ReadOnlySpan<byte> buffer, bool includesParity = true)
    {
        var frames = new List<HfFrame>();
        ReadOnlySpan<byte> timedPrefix = [0, 0, (byte)'H', (byte)'F', 1];
        var timed = buffer.StartsWith(timedPrefix);
        var o = timed ? timedPrefix.Length : 0;
        var headerLength = timed ? 10 : 2;
        while (o + headerLength <= buffer.Length)
        {
            var header = BinaryPrimitives.ReadUInt16BigEndian(buffer[o..]);
            uint? timestamp = timed ? TimerTicksToCarrier(BinaryPrimitives.ReadUInt32BigEndian(buffer[(o + 2)..])) : null;
            uint? duration = timed ? TimerTicksToCarrier(BinaryPrimitives.ReadUInt32BigEndian(buffer[(o + 6)..])) : null;
            o += headerLength;
            var rawBits = header & (timed ? 0x3FFF : 0x7FFF);
            if (rawBits == 0) break;
            var rawBytes = (rawBits + 7) / 8;
            if (o + rawBytes > buffer.Length) break;
            var raw = buffer.Slice(o, rawBytes);
            o += rawBytes;
            var direction = (header & 0x8000) != 0 ? HfDirection.Card : HfDirection.Reader;
            var stripParity = includesParity && (!timed || (header & 0x4000) != 0) && rawBits >= 9 && rawBits % 9 == 0;
            var frame = stripParity
                ? new HfFrame(direction, rawBits / 9 * 8, StripParity(raw, rawBits / 9))
                : new HfFrame(direction, rawBits, raw.ToArray());
            frames.Add(frame with { Timestamp = timestamp, Duration = duration,
                Parity = stripParity ? ExtractParity(raw, rawBits / 9) : null });
        }
        return frames;
    }

    // Hardware capture uses 16 MHz; Proxmark3's ISO14443-A trace uses 13.56 MHz.
    // Integer rounding avoids accumulating drift over long pauses.
    private static uint TimerTicksToCarrier(uint ticks) => (uint)(((ulong)ticks * 339 + 200) / 400);

    /// <summary>Takes the data bits out of a frame sent with a parity bit after each byte.</summary>
    private static byte[] StripParity(ReadOnlySpan<byte> raw, int count)
    {
        var data = new byte[count];
        for (var i = 0; i < count; i++)
        for (var bit = 0; bit < 8; bit++)
        {
            var at = i * 9 + bit;
            if ((raw[at / 8] >> (at % 8) & 1) != 0) data[i] |= (byte)(1 << bit);
        }
        return data;
    }

    private static byte[] ExtractParity(ReadOnlySpan<byte> raw, int count)
    {
        var parity = new byte[(count + 7) / 8];
        for (var i = 0; i < count; i++)
        {
            var bit = i * 9 + 8;
            parity[i / 8] |= (byte)(((raw[bit / 8] >> (bit % 8)) & 1) << (7 - i % 8));
        }
        return parity;
    }

    // ---- Proxmark3 trace -------------------------------------------------

    /// <summary>
    /// Reads a Proxmark3 trace: records of <c>timestamp:le32, duration:le16, length:le16</c> (bit 15 set for a
    /// tag answer), the bytes, then their parity bits. A one-byte frame whose parity byte is 1–7 is a short
    /// frame of that many bits.
    /// </summary>
    public static List<HfFrame> ParseTrace(ReadOnlySpan<byte> trace)
    {
        var frames = new List<HfFrame>();
        var o = 0;
        while (o + 8 <= trace.Length)
        {
            var field = BinaryPrimitives.ReadUInt16LittleEndian(trace[(o + 6)..]);
            var length = field & 0x7FFF;
            var parityLength = length == 0 ? 1 : (length - 1) / 8 + 1;
            if (o + 8 + length + parityLength > trace.Length) break;
            var data = trace.Slice(o + 8, length).ToArray();
            var parity = trace[o + 8 + length];
            var timestamp = BinaryPrimitives.ReadUInt32LittleEndian(trace[o..]);
            var duration = BinaryPrimitives.ReadUInt16LittleEndian(trace[(o + 4)..]);
            var parityBytes = trace.Slice(o + 8 + length, parityLength).ToArray();
            o += 8 + length + parityLength;
            var bits = length == 1 && parity is >= 1 and <= 7 ? parity : length * 8;
            frames.Add(new HfFrame((field & 0x8000) != 0 ? HfDirection.Card : HfDirection.Reader, bits, data)
                { Timestamp = timestamp, Duration = duration, Parity = parityBytes });
        }
        return frames;
    }

    /// <summary>Writes standard Proxmark3 records, preserving captured timing and parity. Legacy captures use estimated timing.</summary>
    public static byte[] BuildTrace(IEnumerable<HfFrame> frames)
    {
        using var ms = new MemoryStream();
        Span<byte> header = stackalloc byte[8];
        uint timestamp = 0;
        foreach (var f in frames)
        {
            var length = f.Data.Length;
            var duration = (ushort)Math.Min(f.Duration ?? (uint)((length * 9 + 1) * 128), ushort.MaxValue);
            timestamp = f.Timestamp ?? timestamp;
            BinaryPrimitives.WriteUInt32LittleEndian(header, timestamp);
            BinaryPrimitives.WriteUInt16LittleEndian(header[4..], duration);
            BinaryPrimitives.WriteUInt16LittleEndian(header[6..], (ushort)(length & 0x7FFF | (f.IsReader ? 0 : 0x8000)));
            ms.Write(header);
            ms.Write(f.Data);
            var parity = f.Parity ?? new byte[length == 0 ? 1 : (length - 1) / 8 + 1];
            if (f.Parity is null && f.IsShort) parity[0] = (byte)f.Bits;
            else if (f.Parity is null)
                for (var i = 0; i < length; i++)
                    if (OddParityBit(f.Data[i]) != 0) parity[i >> 3] |= (byte)(1 << (7 - (i & 7)));
            ms.Write(parity);
            timestamp = unchecked(timestamp + duration);
        }
        return ms.ToArray();
    }

    private static int OddParityBit(byte b) => (System.Numerics.BitOperations.PopCount(b) & 1) ^ 1;

    // ---- Annotation ------------------------------------------------------

    /// <summary>
    /// Names each frame, card answers by the command they answer. Once a MIFARE Classic authentication
    private readonly record struct AuthMatch(uint NtPlain, uint NrPlain, uint ArPlain, uint? AtPlain, Crypto1State? PostAuthState);

    /// <summary>
    /// Names each frame, card answers by the command they answer. When <paramref name="keys"/> contains the
    /// authenticating sector key(s), MIFARE Classic Crypto1 authentications and subsequent encrypted traffic
    /// (including nested authentications) are decrypted in the returned labels while leaving <see cref="HfFrame.Data"/> intact.
    /// </summary>
    public static List<HfAnnotatedFrame> Annotate(IReadOnlyList<HfFrame> frames) => Annotate(frames, null);

    /// <inheritdoc cref="Annotate(IReadOnlyList{HfFrame})"/>
    public static List<HfAnnotatedFrame> Annotate(IReadOnlyList<HfFrame> frames, IEnumerable<ulong>? keys)
    {
        var candidateKeys = NormalizeKeys(keys);
        var result = new List<HfAnnotatedFrame>(frames.Count);
        uint uid = 0;
        var encrypted = false;
        // 0: none, 1: AUTH sent (card nonce next), 2: card nonce sent (reader's nr || ar next), 3: card's at next.
        var auth = 0;
        var authNested = false;
        AuthMatch? authMatch = null;
        Crypto1State? cipher = null;
        // 0: none, 1: 16-byte WRITE payload (+CRC) next, 2: 4-byte value operand (+CRC) next.
        var followUp = 0;
        HfFrame? command = null;
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            var d = f.Data;
            if (!encrypted && TryGetUidSelect(f, out var selectedUid))
                uid = selectedUid;

            string label;
            var isEncrypted = false;
            if (auth == 1 && !f.IsReader && d.Length == 4)
            {
                authMatch = candidateKeys.Length > 0 ? TryMatchNextAuth(frames, i, uid, authNested, candidateKeys) : null;
                isEncrypted = authNested && authMatch is null;
                label = authNested && authMatch is { } match
                    ? string.Format(Strings.Sniff_CardNonce, $"{match.NtPlain:X8}")
                    : string.Format(Strings.Sniff_CardNonce, f.Hex);
                auth = 2;
            }
            else if (auth == 2 && f.IsReader && d.Length == 8)
            {
                label = authMatch is { } match
                    ? string.Format(Strings.Sniff_ReaderAnswerDec, $"{match.NrPlain:X8}", $"{match.ArPlain:X8}")
                    : string.Format(Strings.Sniff_ReaderAnswerEnc, Convert.ToHexString(d, 0, 4), Convert.ToHexString(d, 4, 4));
                auth = 3;
                encrypted = true;
                cipher = null;
                followUp = 0;
            }
            else if (auth == 3 && !f.IsReader && d.Length == 4)
            {
                if (authMatch is { AtPlain: { } at, PostAuthState: { } nextCipher })
                {
                    label = string.Format(Strings.Sniff_CardAnswerDec, $"{at:X8}");
                    cipher = nextCipher;
                }
                else
                {
                    label = string.Format(Strings.Sniff_CardAnswerEnc, f.Hex);
                    cipher = null;
                }
                auth = 0;
                authMatch = null;
                authNested = false;
            }
            else
            {
                auth = 0;
                authMatch = null;
                authNested = false;
                if (f.IsReader && f.IsShort)
                {
                    encrypted = false;
                    cipher = null;
                    followUp = 0;
                    label = ReaderLabel(f);
                }
                else if (encrypted && cipher is { } active && TryDecryptFrame(ref active, f, ref followUp, out var decryptedLabel, out var startedNestedAuth, out var halted))
                {
                    cipher = halted ? null : active;
                    if (halted) encrypted = false;
                    if (startedNestedAuth)
                    {
                        auth = 1;
                        authNested = true;
                    }
                    label = decryptedLabel;
                }
                else
                {
                    cipher = null;
                    followUp = 0;
                    if (IsAuth(f) || (encrypted && f.IsReader && IsSelect(f) && f.CrcOk == true))
                    {
                        encrypted = false;
                        if (TryGetUidSelect(f, out var resetUid)) uid = resetUid;
                    }
                    if (encrypted)
                    {
                        isEncrypted = true;
                        label = f.IsReader && d.Length == 4 ? Strings.Sniff_EncryptedCommand : Strings.Sniff_Encrypted;
                    }
                    else
                    {
                        label = f.IsReader ? ReaderLabel(f) : CardLabel(f, command);
                        if (IsAuth(f))
                        {
                            auth = 1;
                            authNested = false;
                        }
                    }
                }
            }
            if (f.IsReader) command = f;
            long? gap = i > 0 && f.Timestamp is { } start &&
                frames[i - 1] is { Timestamp: { } previous, Duration: { } duration }
                ? (long)unchecked(start - previous) - duration : null;
            result.Add(new HfAnnotatedFrame(i, f, label, isEncrypted) { Gap = gap });
        }
        return result;
    }

    private static ulong[] NormalizeKeys(IEnumerable<ulong>? keys)
    {
        if (keys is null) return [];
        var unique = new List<ulong>();
        var seen = new HashSet<ulong>();
        foreach (var raw in keys)
        {
            var masked = raw & 0xFFFF_FFFF_FFFF;
            if (seen.Add(masked)) unique.Add(masked);
        }
        return [.. unique];
    }

    private static AuthMatch? TryMatchNextAuth(
        IReadOnlyList<HfFrame> frames, int ntIndex, uint uid, bool nested, ReadOnlySpan<ulong> keys)
    {
        if (ntIndex + 1 >= frames.Count || frames[ntIndex + 1] is not { IsReader: true, Data.Length: 8 } nrAr)
            return null;
        var ntWire = BinaryPrimitives.ReadUInt32BigEndian(frames[ntIndex].Data);
        var nrEnc = BinaryPrimitives.ReadUInt32BigEndian(nrAr.Data);
        var arEnc = BinaryPrimitives.ReadUInt32BigEndian(nrAr.Data.AsSpan(4));
        uint? atEnc = ntIndex + 2 < frames.Count && frames[ntIndex + 2] is { IsReader: false, Data.Length: 4 } a
            ? BinaryPrimitives.ReadUInt32BigEndian(a.Data) : null;

        AuthMatch? partial = null;
        foreach (var key in keys)
        {
            var state = new Crypto1State(key);
            var ntPlain = nested ? ntWire ^ state.Crypto1Word(uid ^ ntWire, isEncrypted: true) : ntWire;
            if (!nested) state.Crypto1Word(uid ^ ntWire);
            var nrPlain = nrEnc ^ state.Crypto1Word(nrEnc, isEncrypted: true);
            var arPlain = arEnc ^ state.Crypto1Word();
            if (arPlain != Crypto1.PrngSuccessor(ntPlain, 64)) continue;
            if (atEnc is { } encAt)
            {
                var atPlain = encAt ^ state.Crypto1Word();
                if (atPlain == Crypto1.PrngSuccessor(ntPlain, 96))
                    return new AuthMatch(ntPlain, nrPlain, arPlain, atPlain, state);
                if (!nested) partial ??= new AuthMatch(ntPlain, nrPlain, arPlain, null, null);
                continue;
            }
            if (!nested) return new AuthMatch(ntPlain, nrPlain, arPlain, null, null);
        }
        return partial;
    }

    private static bool TryDecryptFrame(
        ref Crypto1State state, HfFrame f, ref int followUp, out string label, out bool startedNestedAuth, out bool halted)
    {
        startedNestedAuth = false;
        halted = false;
        label = "";
        var d = f.Data;
        if (!f.IsReader && f.Bits == 4 && d.Length >= 1)
        {
            byte nib = 0;
            for (var bit = 0; bit < 4; bit++)
                nib |= (byte)(((state.Crypto1Bit() ^ (d[0] >> bit)) & 1) << bit);
            if (nib != 0x0A) followUp = 0;
            label = nib == 0x0A ? "ACK" : $"NAK {nib:X1}";
            return true;
        }
        if (d.Length == 0 || f.IsShort) return false;

        Span<byte> plain = d.Length <= 64 ? stackalloc byte[d.Length] : new byte[d.Length];
        for (var i = 0; i < d.Length; i++)
            plain[i] = (byte)(d[i] ^ state.Crypto1Byte());

        if (!HasValidCrcA(plain)) return false;

        if (!f.IsReader && d.Length == 18)
        {
            label = $"{Strings.Sniff_Data16}: {Convert.ToHexString(plain[..16])}";
            return true;
        }
        if (f.IsReader && followUp == 1 && d.Length == 18)
        {
            followUp = 0;
            label = string.Format(Strings.Sniff_WriteData16, Convert.ToHexString(plain[..16]));
            return true;
        }
        if (f.IsReader && followUp == 2 && d.Length == 6)
        {
            followUp = 0;
            var amount = BinaryPrimitives.ReadInt32LittleEndian(plain);
            label = string.Format(Strings.Sniff_ValueOperand, amount, Convert.ToHexString(plain[..4]));
            return true;
        }
        if (f.IsReader && d.Length == 4)
        {
            followUp = 0;
            switch (plain[0])
            {
                case 0x30:
                    label = $"READ block {plain[1]}";
                    return true;
                case 0xA0:
                    followUp = 1;
                    label = $"WRITE block {plain[1]}";
                    return true;
                case 0xC0:
                    followUp = 2;
                    label = $"DECREMENT block {plain[1]}";
                    return true;
                case 0xC1:
                    followUp = 2;
                    label = $"INCREMENT block {plain[1]}";
                    return true;
                case 0xC2:
                    followUp = 2;
                    label = $"RESTORE block {plain[1]}";
                    return true;
                case 0xB0:
                    label = $"TRANSFER block {plain[1]}";
                    return true;
                case 0x60 or 0x61:
                    startedNestedAuth = true;
                    label = $"AUTH key {(plain[0] == 0x60 ? 'A' : 'B')}, block {plain[1]} (sector {MifareClassic.SectorOfBlock(plain[1])})";
                    return true;
                case 0x50 when plain[1] == 0x00:
                    halted = true;
                    label = "HALT";
                    return true;
                default:
                    label = $"{Strings.Sniff_Command} {plain[0]:X2} {plain[1]:X2}";
                    return true;
            }
        }
        return false;
    }

    private static bool HasValidCrcA(ReadOnlySpan<byte> frame) =>
        frame.Length >= 3 && CrcA(frame[..^2]) == (ushort)(frame[^2] | (frame[^1] << 8));

    private static bool TryGetUidSelect(HfFrame f, out uint uid)
    {
        if (f is { IsReader: true, Data: [0x93 or 0x95 or 0x97, 0x70, var u0, var u1, var u2, var u3, ..] } && u0 != 0x88)
        {
            uid = (uint)(u0 << 24 | u1 << 16 | u2 << 8 | u3);
            return true;
        }
        uid = 0;
        return false;
    }

    private static bool IsAuth(HfFrame f) =>
        f is { IsReader: true, Data: [0x60 or 0x61, _, _, _], CrcOk: true };

    private static bool IsSelect(HfFrame? f) =>
        f is { IsReader: true, Data: [0x93 or 0x95 or 0x97, 0x70, ..] };

    private static string ReaderLabel(HfFrame f)
    {
        var d = f.Data;
        if (d.Length == 0) return Strings.Common_Empty;
        var b0 = d[0];
        if (f.IsShort)
            return b0 switch
            {
                0x26 => "REQA",
                0x52 => "WUPA",
                0x40 => "Magic WUPC1 (Gen1a)",
                _ => string.Format(Strings.Sniff_ShortFrame, b0, f.Bits),
            };

        switch (b0)
        {
            case 0x93 or 0x95 or 0x97:
                var level = b0 == 0x93 ? 1 : b0 == 0x95 ? 2 : 3;
                if (d is [_, 0x70, _, _, _, _, _, ..])
                    return d[2] == 0x88 ? string.Format(Strings.Sniff_SelectCascade, level, Convert.ToHexString(d, 3, 3))
                        : $"SELECT CL{level}: UID {Convert.ToHexString(d, 2, 4)}";
                return $"ANTICOLLISION CL{level}";
            case 0x50 when d is [_, 0x00, _, _]: return "HALT";
            case 0xE0 when d.Length >= 2: return $"RATS (FSDI {d[1] >> 4}, CID {d[1] & 0x0F})";
            case 0x60 or 0x61 when d.Length == 4:
                return $"AUTH key {(b0 == 0x60 ? 'A' : 'B')}, block {d[1]} (sector {MifareClassic.SectorOfBlock(d[1])})";
            case 0x60 when d.Length == 3: return "GET_VERSION (Ultralight / NTAG)";
            case 0x30 when d.Length == 4: return $"READ block / page {d[1]}";
            case 0xA0 when d.Length == 4: return $"WRITE block {d[1]}";
            case 0xA2 when d.Length == 8: return $"WRITE page {d[1]} (Ultralight)";
            case 0x1B when d.Length == 7: return "PWD_AUTH (Ultralight / NTAG)";
            case 0x3C when d.Length == 4: return "READ_SIG (Ultralight / NTAG)";
            case 0x43 when d.Length == 1: return "Magic WUPC2 (Gen1a)";
            case 0xC2 when d.Length == 3: return "S(DESELECT)";
            case 0xF2 when d.Length >= 3: return "S(WTX)";
            case >= 0xD0 and <= 0xDF when d.Length == 5: return "PPS";
        }

        // ISO14443-4 I-block: PCB, optional CID, then an APDU.
        if ((b0 & 0xE2) == 0x02 && d.Length >= 3)
        {
            var at = (b0 & 0x08) != 0 ? 2 : 1;
            var end = d.Length - (f.CrcOk == true ? 2 : 0);
            return end > at ? Apdu(d.AsSpan(at, end - at)) : "I-block";
        }
        if ((b0 & 0xE6) == 0xA2) return (b0 & 0x10) != 0 ? "R(NAK)" : "R(ACK)";
        return f.CrcOk == true ? Strings.Sniff_Command : Strings.Sniff_UnknownCommand;
    }

    /// <summary>
    /// Names a card answer from the command before it. The Chameleon's own answers come without CRC (its radio
    /// adds it); answers from a Proxmark3 trace carry one.
    /// </summary>
    private static string CardLabel(HfFrame f, HfFrame? command)
    {
        var d = f.Data;
        if (d.Length == 0) return Strings.Common_Empty;
        var body = f.CrcOk == true ? d.AsSpan(0, d.Length - 2) : d;
        if (f.Bits == 4) return d[0] == 0x0A ? "ACK" : $"NAK {d[0]:X1}";
        if (command is { IsShort: true } && d.Length == 2) return $"ATQA {d[1]:X2}{d[0]:X2}";
        if (command is { Data: [0x93 or 0x95 or 0x97, ..] } && !IsSelect(command) && d.Length == 5)
        {
            var bcc = (d[0] ^ d[1] ^ d[2] ^ d[3]) == d[4] ? Strings.Sniff_BccOk : Strings.Sniff_BccWrong;
            return d[0] == 0x88 ? string.Format(Strings.Sniff_UidPartCascade, Convert.ToHexString(d, 1, 3), bcc)
                : $"UID {Convert.ToHexString(d, 0, 4)}, {bcc}";
        }
        if (IsSelect(command) && body.Length == 1)
            return SakType(body[0]) is { } type ? $"SAK {body[0]:X2}: {type}" : $"SAK {body[0]:X2}";
        if (command is { Data: [0xE0, ..] }) return "ATS";
        if (command is { Data: [0x30, _, _, _] } && body.Length == 16) return Strings.Sniff_Data16;
        if (command is { Data: [0x60, _, _] } && body.Length == 8) return Strings.Sniff_Version;
        if (command is { Data: [0x3C, ..] } && body.Length == 32) return Strings.Cards_Signature;
        if (command is { Data: [var pcb, ..] } && (pcb & 0xE2) == 0x02 && body.Length >= 3)
        {
            var sw = Sw(body[^2], body[^1]);
            return string.Format(Strings.Sniff_Response, body[^2], body[^1]) + (sw is null ? "" : $": {sw}");
        }
        return Strings.Sniff_CardAnswer;
    }

    private static string Apdu(ReadOnlySpan<byte> a)
    {
        if (a.Length < 4) return "I-block";
        byte cla = a[0], ins = a[1], p1 = a[2], p2 = a[3];
        if (cla == 0x00 && ins == 0xA4)
        {
            if (a.Length > 5 && a.Length >= 5 + a[4] && p1 == 0x04)
            {
                var aid = Convert.ToHexString(a.Slice(5, a[4]));
                return AidName(aid) is { } name ? $"SELECT AID {aid} ({name})" : $"SELECT AID {aid}";
            }
            return "SELECT FILE";
        }
        return (cla, ins) switch
        {
            (0x00, 0xB0) => $"READ BINARY offset {(p1 << 8) | p2}",
            (0x00, 0xB2) => $"READ RECORD {p1}, SFI {p2 >> 3}",
            (0x00, 0xD6) => "UPDATE BINARY",
            (0x00, 0x20) => "VERIFY PIN",
            (0x00, 0x84) => "GET CHALLENGE",
            (0x00, 0x88) => "INTERNAL AUTHENTICATE",
            (0x00, 0x82) => "EXTERNAL AUTHENTICATE",
            (0x80, 0xA8) => "GET PROCESSING OPTIONS (EMV)",
            (0x80, 0xCA) => $"GET DATA {p1:X2}{p2:X2}" + (((p1 << 8) | p2) switch
            {
                0x9F36 => " (ATC)",
                0x9F13 => " (last online ATC)",
                0x9F17 => " (PIN try counter)",
                0x9F4F => " (log format)",
                _ => "",
            }),
            (0x80, 0xAE) => "GENERATE AC (EMV), requesting " + (p1 & 0xC0) switch
            {
                0x00 => "AAC",
                0x40 => "TC",
                0x80 => "ARQC",
                _ => "RFU",
            },
            (0x90, _) => $"DESFire command {ins:X2}",
            _ => $"APDU {cla:X2} {ins:X2} {p1:X2} {p2:X2}",
        };
    }

    private static string? AidName(string aid) => aid switch
    {
        "325041592E5359532E4444463031" => "PPSE",
        "315041592E5359532E4444463031" => "PSE",
        "A0000000031010" => "Visa",
        "A0000000032010" => "Visa Electron",
        "A0000000038010" => "Visa Plus",
        "A0000000041010" => "Mastercard",
        "A0000000043060" => "Maestro",
        "A00000002501" => "American Express",
        "A0000006581010" => "Mir",
        "A0000003330101" => "UnionPay",
        "D2760000850101" => "NDEF",
        "D2760000850100" => "NDEF (v1)",
        _ => null,
    };

    private static string? SakType(byte sak) => sak switch
    {
        0x00 => "Ultralight / NTAG",
        0x04 => Strings.Sniff_UidNotComplete,
        0x08 => "MIFARE Classic 1K",
        0x09 => "MIFARE Mini",
        0x10 => "MIFARE Plus 2K",
        0x11 => "MIFARE Plus 4K",
        0x18 => "MIFARE Classic 4K",
        0x19 => "MIFARE Classic 2K",
        0x20 => "ISO14443-4 (DESFire, Plus SL3, EMV…)",
        0x28 => Strings.Sniff_SmartMx1K,
        0x38 => Strings.Sniff_SmartMx4K,
        _ => null,
    };

    private static string? Sw(byte sw1, byte sw2) => ((sw1 << 8) | sw2) switch
    {
        0x9000 => "OK",
        0x6700 => Strings.Sniff_SwWrongLength,
        0x6982 => Strings.Sniff_SwSecurity,
        0x6985 => Strings.Sniff_SwConditions,
        0x6A82 => Strings.Sniff_SwFileNotFound,
        0x6A83 => Strings.Sniff_SwRecordNotFound,
        0x6A86 => Strings.Sniff_SwBadP1P2,
        0x6D00 => Strings.Sniff_SwInsUnsupported,
        0x6E00 => Strings.Sniff_SwClaUnsupported,
        _ when sw1 == 0x61 => string.Format(Strings.Sniff_SwBytesAvailable, sw2),
        _ when sw1 == 0x6C => string.Format(Strings.Sniff_SwWrongLe, sw2),
        _ when sw1 == 0x91 => Strings.Sniff_SwDesfire,
        _ => null,
    };

    // ---- Summary -----------------------------------------------------------

    public static HfSniffSummary Summarize(IReadOnlyList<HfFrame> frames)
    {
        var uid = new List<byte>();
        byte[]? atqa = null;
        byte? sak = null;
        bool rats = false, arqc = false, tc = false, halted = false;
        var aids = new List<string>();
        var auths = new List<(int, MfKeyType)>();
        foreach (var (f, i) in frames.Select((f, i) => (f, i)))
        {
            var d = f.Data;
            if (d.Length == 0) continue;
            if (!f.IsReader)
            {
                if (d.Length == 2 && i > 0 && frames[i - 1].IsShort) atqa = [d[1], d[0]];
                if (i > 0 && IsSelect(frames[i - 1]) && (d.Length == 1 || d.Length == 3 && f.CrcOk == true))
                    sak = d[0];
                continue;
            }
            switch (d[0])
            {
                case 0x93 or 0x95 or 0x97 when d is [_, 0x70, _, _, _, _, _, ..]:
                    if (d[0] == 0x93) uid.Clear();
                    uid.AddRange(d[2] == 0x88 ? d[3..6] : d[2..6]);
                    break;
                case 0xE0 when d.Length >= 2:
                    rats = true;
                    break;
                case 0x50 when d is [_, 0, _, _]:
                    halted = true;
                    break;
            }
            if (IsAuth(f) && !auths.Contains((d[1], d[0] == 0x60 ? MfKeyType.A : MfKeyType.B)))
                auths.Add((d[1], d[0] == 0x60 ? MfKeyType.A : MfKeyType.B));
            var label = ReaderLabel(f);
            if (label.StartsWith("SELECT AID ") && !aids.Contains(label[11..])) aids.Add(label[11..]);
            if (label.EndsWith("requesting ARQC")) arqc = true;
            if (label.EndsWith("requesting TC")) tc = true;
        }
        return new HfSniffSummary(frames.Count(f => f.IsReader), frames.Count(f => !f.IsReader),
            uid.Count > 0 ? uid.ToArray() : null, atqa, sak, rats, aids, auths, arqc, tc, halted);
    }

    // ---- Authentications ---------------------------------------------------

    /// <summary>
    /// The plain authentications: AUTH, the card nonce, the reader's nr || ar and the card's at if it followed.
    /// The UID is the last four bytes of the one selected before, the part Crypto1 is keyed with.
    /// </summary>
    public static List<HfAuthExchange> AuthExchanges(IReadOnlyList<HfFrame> frames)
    {
        var result = new List<HfAuthExchange>();
        uint uid = 0;
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (TryGetUidSelect(f, out var selectedUid))
                uid = selectedUid;
            if (!IsAuth(f) || i + 2 >= frames.Count) continue;
            if (frames[i + 1] is not { IsReader: false, Data.Length: 4 } nt
                || frames[i + 2] is not { IsReader: true, Data.Length: 8 } nrAr) continue;
            uint? at = i + 3 < frames.Count && frames[i + 3] is { IsReader: false, Data.Length: 4 } a
                ? BinaryPrimitives.ReadUInt32BigEndian(a.Data) : null;
            result.Add(new HfAuthExchange(uid, f.Data[1], f.Data[0] == 0x60 ? MfKeyType.A : MfKeyType.B,
                BinaryPrimitives.ReadUInt32BigEndian(nt.Data),
                BinaryPrimitives.ReadUInt32BigEndian(nrAr.Data),
                BinaryPrimitives.ReadUInt32BigEndian(nrAr.Data.AsSpan(4)), at));
        }
        return result;
    }

    public static List<HfAuthGroup> GroupAuths(IEnumerable<HfAuthExchange> exchanges) =>
        exchanges.GroupBy(e => (e.Uid, e.Block, e.KeyType))
            .Select(g => new HfAuthGroup(g.Key.Uid, g.Key.Block, g.Key.KeyType, g.ToList()))
            .ToList();

    // ---- CRC_A ---------------------------------------------------------------

    /// <summary>ISO14443-A CRC (CRC_A): initial value 0x6363, reflected polynomial 0x8408.</summary>
    public static ushort CrcA(ReadOnlySpan<byte> data)
    {
        ushort crc = 0x6363;
        foreach (var b in data)
        {
            var ch = (byte)(b ^ (byte)crc);
            ch ^= (byte)(ch << 4);
            crc = (ushort)((crc >> 8) ^ (ch << 8) ^ (ch << 3) ^ (ch >> 4));
        }
        return crc;
    }
}
