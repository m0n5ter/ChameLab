using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Crypto;
using Xunit;

namespace ChameLab.Tests;

public class HfSniffTests
{
    private const uint Uid = 0x12345678;
    private const ulong Key = 0xA0A1A2A3A4A5;

    /// <summary>A reader frame as the firmware stores it: a parity bit after each byte, least significant bit first.</summary>
    private static IEnumerable<byte> ReaderFrame(params byte[] data)
    {
        var bits = new List<int>();
        foreach (var b in data)
        {
            for (var i = 0; i < 8; i++) bits.Add(b >> i & 1);
            bits.Add(Crypto1.OddParity8(b));
        }
        var packed = new byte[(bits.Count + 7) / 8];
        for (var i = 0; i < bits.Count; i++) packed[i / 8] |= (byte)(bits[i] << (i % 8));
        return new[] { (byte)(bits.Count >> 8), (byte)bits.Count }.Concat(packed);
    }

    /// <summary>A card answer as the firmware stores it: plain bytes, bit 15 of the length set.</summary>
    private static IEnumerable<byte> CardFrame(params byte[] data) =>
        new[] { (byte)(0x80 | data.Length * 8 >> 8), (byte)(data.Length * 8) }.Concat(data);

    private static IEnumerable<byte> ShortFrame(byte value) => new byte[] { 0, 7, value };

    private static byte[] WithCrc(params byte[] data)
    {
        var crc = HfSniff.CrcA(data);
        return [.. data, (byte)crc, (byte)(crc >> 8)];
    }

    private static byte[] Be(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];

    /// <summary>A genuine authentication with <see cref="Key"/>: the reader's encrypted nr || ar and the card's at.</summary>
    private static (uint NrEnc, uint ArEnc, uint AtEnc) Authenticate(uint nt, uint nr)
    {
        var s = new Crypto1State(Key);
        Crypto1.Crypto1Word(ref s, Uid ^ nt);
        var nrEnc = nr ^ Crypto1.Crypto1Word(ref s, nr);
        var arEnc = Crypto1.PrngSuccessor(nt, 64) ^ Crypto1.Crypto1Word(ref s);
        var atEnc = Crypto1.PrngSuccessor(nt, 96) ^ Crypto1.Crypto1Word(ref s);
        return (nrEnc, arEnc, atEnc);
    }

    /// <summary>REQA, anticollision and SELECT of <see cref="Uid"/>, then an AUTH of block 4 with key A.</summary>
    private static IEnumerable<byte> Session(uint nt, uint nr, bool cardAnswers)
    {
        var (nrEnc, arEnc, atEnc) = Authenticate(nt, nr);
        var uid = Be(Uid);
        var bcc = (byte)(uid[0] ^ uid[1] ^ uid[2] ^ uid[3]);
        var frames = ShortFrame(0x26)
            .Concat(CardFrame(0x04, 0x00))
            .Concat(ReaderFrame(0x93, 0x20))
            .Concat(CardFrame([.. uid, bcc]))
            .Concat(ReaderFrame(WithCrc([0x93, 0x70, .. uid, bcc])))
            .Concat(CardFrame(0x08))
            .Concat(ReaderFrame(WithCrc(0x60, 0x04)))
            .Concat(CardFrame(Be(nt)))
            .Concat(ReaderFrame([.. Be(nrEnc), .. Be(arEnc)]));
        return cardAnswers ? frames.Concat(CardFrame(Be(atEnc))).Concat(ReaderFrame(0x11, 0x22, 0x33, 0x44)) : frames;
    }

    [Fact]
    public void ParsesFramesStrippingParity()
    {
        var frames = HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, cardAnswers: false).ToArray());
        Assert.Equal(9, frames.Count);
        Assert.True(frames[0].IsShort);
        Assert.Equal(7, frames[0].Bits);
        Assert.Equal("0400", frames[1].Hex);
        Assert.Equal(HfDirection.Card, frames[1].Direction);
        Assert.Equal("9320", frames[2].Hex);
        Assert.Equal(16, frames[2].Bits);
        Assert.True(frames[4].CrcOk);
        Assert.Equal(WithCrc(0x60, 0x04), frames[6].Data);
    }

    [Fact]
    public void LabelsTheSessionAndMarksItEncryptedAfterAuth()
    {
        var frames = HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, cardAnswers: true).ToArray());
        var labels = HfSniff.Annotate(frames);
        Assert.Equal("REQA", labels[0].Label);
        Assert.Equal("ATQA 0004", labels[1].Label);
        Assert.Equal("ANTICOLLISION CL1", labels[2].Label);
        Assert.StartsWith("UID 12345678, BCC ok", labels[3].Label);
        Assert.Equal("SELECT CL1: UID 12345678", labels[4].Label);
        Assert.Equal("SAK 08: MIFARE Classic 1K", labels[5].Label);
        Assert.Equal("AUTH key A, block 4 (sector 1)", labels[6].Label);
        Assert.StartsWith("Card nonce nt = 01200145", labels[7].Label);
        Assert.StartsWith("Reader answer, encrypted", labels[8].Label);
        Assert.StartsWith("Card answer, encrypted: at", labels[9].Label);
        Assert.True(labels[10].IsEncrypted);
        Assert.False(labels[6].IsEncrypted);
    }

    [Fact]
    public void SummarizesCardAndAuths()
    {
        var s = HfSniff.Summarize(HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, false).ToArray()));
        Assert.Equal("12345678", Convert.ToHexString(s.Uid!));
        Assert.Equal("0004", Convert.ToHexString(s.Atqa!));
        Assert.Equal((byte)0x08, s.Sak);
        Assert.Equal([(4, MfKeyType.A)], s.Auths);
        Assert.Equal(5, s.ReaderFrames);
        Assert.Equal(4, s.CardFrames);
    }

    [Fact]
    public void Mfkey32RecoversTheReaderKeyFromTwoAuths()
    {
        var buffer = Session(0x01200145, 0x11223344, false).Concat(Session(0x0F8C3C0B, 0x55667788, false)).ToArray();
        var groups = HfSniff.GroupAuths(HfSniff.AuthExchanges(HfSniff.ParseChameleon(buffer)));
        var group = Assert.Single(groups);
        Assert.Equal(Uid, group.Uid);
        Assert.Equal(2, group.Exchanges.Count);
        Assert.All(group.Exchanges, e => Assert.Null(e.AtEnc));
        Assert.Equal((Key, "mfkey32"), Mfkey32Recovery.Recover(group));
    }

    [Fact]
    public void Mfkey64RecoversTheKeyFromOneAcceptedAuth()
    {
        var groups = HfSniff.GroupAuths(HfSniff.AuthExchanges(
            HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, cardAnswers: true).ToArray())));
        var group = Assert.Single(groups);
        Assert.NotNull(group.Exchanges[0].AtEnc);
        Assert.Equal((Key, "mfkey64"), Mfkey32Recovery.Recover(group));
    }

    [Fact]
    public void OneUnansweredAuthIsNotEnough()
    {
        var group = Assert.Single(HfSniff.GroupAuths(HfSniff.AuthExchanges(
            HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, false).ToArray()))));
        Assert.Null(Mfkey32Recovery.Recover(group));
    }

    [Fact]
    public void ProxmarkTraceRoundTrips()
    {
        var frames = HfSniff.ParseChameleon(Session(0x01200145, 0x11223344, true).ToArray());
        var back = HfSniff.ParseTrace(HfSniff.BuildTrace(frames));
        Assert.Equal(frames.Count, back.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            Assert.Equal(frames[i].Direction, back[i].Direction);
            Assert.Equal(frames[i].Bits, back[i].Bits);
            Assert.Equal(frames[i].Data, back[i].Data);
        }
    }

    private static byte[] TimedFrame(byte[] legacy, uint start, uint duration)
    {
        var frame = new byte[legacy.Length + 8];
        legacy.AsSpan(0, 2).CopyTo(frame);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(2), start);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(6), duration);
        legacy.AsSpan(2).CopyTo(frame.AsSpan(10));
        return frame;
    }

    [Fact]
    public void HardwareTimingKeepsInitialWaitAndRealPausesInProxmarkUnits()
    {
        byte[] buffer = [0, 0, (byte)'H', (byte)'F', 1,
            .. TimedFrame(ShortFrame(0x26).ToArray(), 16_000_000, 16_000),
            .. TimedFrame(CardFrame(0x04, 0x00).ToArray(), 16_032_000, 32_000)];
        var frames = HfSniff.ParseChameleon(buffer);
        Assert.Equal(2, frames.Count);
        Assert.Equal(13_560_000u, frames[0].Timestamp);
        Assert.Equal((ushort)13_560, frames[0].Duration);
        Assert.Equal(13_587_120u, frames[1].Timestamp);
        Assert.Equal((ushort)27_120, frames[1].Duration);
        Assert.Equal("0400", frames[1].Hex);
        var annotated = HfSniff.Annotate(frames);
        Assert.Null(annotated[0].Gap);
        Assert.Equal(13_560L, annotated[1].Gap);
        Assert.All(annotated, f => Assert.True(f.HasTiming));
        var back = HfSniff.ParseTrace(HfSniff.BuildTrace(frames));
        Assert.Equal(frames.Select(f => (f.Timestamp, f.Duration)), back.Select(f => (f.Timestamp, f.Duration)));
    }

    [Fact]
    public void LegacyCaptureDoesNotClaimMeasuredTiming()
    {
        var frames = HfSniff.ParseChameleon(ShortFrame(0x26).Concat(CardFrame(4, 0)).ToArray());
        Assert.All(frames, f => { Assert.Null(f.Timestamp); Assert.Null(f.Duration); });
        Assert.All(HfSniff.Annotate(frames), f => { Assert.False(f.HasTiming); Assert.Empty(f.TimingText); });
    }

    [Fact]
    public void TimedCaptureHandlesThirtySecondsAndProxmarkDurationLimit()
    {
        byte[] buffer = [0, 0, (byte)'H', (byte)'F', 1,
            .. TimedFrame(ShortFrame(0x26).ToArray(), 480_000_000, 160_000)];
        var frame = Assert.Single(HfSniff.ParseChameleon(buffer));
        Assert.Equal(406_800_000u, frame.Timestamp);
        Assert.Equal(135_600u, frame.Duration);
        Assert.Equal((uint)ushort.MaxValue, Assert.Single(HfSniff.ParseTrace(HfSniff.BuildTrace([frame]))).Duration);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(14)]
    [InlineData(15)]
    public void TruncatedTimedFrameIsNotPresentedAsComplete(int length)
    {
        byte[] buffer = [0, 0, (byte)'H', (byte)'F', 1,
            .. TimedFrame(ShortFrame(0x26).ToArray(), 16_000, 1_000)];
        Assert.Empty(HfSniff.ParseChameleon(buffer.AsSpan(0, length)));
    }

    [Fact]
    public void ImportedProxmarkTimingAndEncryptedParityRoundTripUnchanged()
    {
        // Independent Proxmark record: nonzero LE start, duration, tag flag,
        // four data bytes and intentionally noncomputed parity.
        byte[] trace = [0x78, 0x56, 0x34, 0x12, 0x34, 0x12, 4, 0x80, 0x11, 0x22, 0x33, 0x44, 0xA0];
        var frame = Assert.Single(HfSniff.ParseTrace(trace));
        Assert.Equal(0x12345678u, frame.Timestamp);
        Assert.Equal((ushort)0x1234, frame.Duration);
        Assert.Equal(trace, HfSniff.BuildTrace([frame]));
    }

    [Fact]
    public void TimedFormatDistinguishesPlainNineByteAnswerFromInterleavedParity()
    {
        byte[] data = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99];
        var reader = ReaderFrame(data).ToArray();
        reader[0] |= 0x40;
        byte[] buffer = [0, 0, (byte)'H', (byte)'F', 1,
            .. TimedFrame(reader, 1_000, 2_000), .. TimedFrame(CardFrame(data).ToArray(), 4_000, 2_000)];
        var frames = HfSniff.ParseChameleon(buffer);
        Assert.Equal(2, frames.Count);
        Assert.All(frames, f => { Assert.Equal(72, f.Bits); Assert.Equal(data, f.Data); });
        Assert.NotNull(frames[0].Parity);
        Assert.Equal(data, HfSniff.ParseTrace(HfSniff.BuildTrace(frames))[1].Data);
    }

    [Fact]
    public void FrameGapHandlesTimestampWrap()
    {
        HfFrame[] frames = [
            new(HfDirection.Reader, 7, [0x26]) { Timestamp = uint.MaxValue - 100, Duration = 50 },
            new(HfDirection.Card, 16, [4, 0]) { Timestamp = 99, Duration = 80 }];
        Assert.Equal(150L, HfSniff.Annotate(frames)[1].Gap);
    }

    [Fact]
    public void LabelsIso14443Apdus()
    {
        byte[] select = [0x02, 0x00, 0xA4, 0x04, 0x00, 0x07, 0xA0, 0x00, 0x00, 0x00, 0x03, 0x10, 0x10, 0x00];
        var buffer = ReaderFrame(WithCrc(0xE0, 0x80)).Concat(CardFrame(0x05, 0x78, 0x80, 0x70, 0x02))
            .Concat(ReaderFrame(WithCrc(select))).Concat(CardFrame(0x02, 0x6A, 0x82)).ToArray();
        var labels = HfSniff.Annotate(HfSniff.ParseChameleon(buffer));
        Assert.Equal("RATS (FSDI 8, CID 0)", labels[0].Label);
        Assert.Equal("ATS", labels[1].Label);
        Assert.Equal("SELECT AID A0000000031010 (Visa)", labels[2].Label);
        Assert.Equal("Response 6A82: file not found", labels[3].Label);
        Assert.Equal(["A0000000031010 (Visa)"], HfSniff.Summarize(HfSniff.ParseChameleon(buffer)).Aids);
    }

    [Fact]
    public void CrcAMatchesTheStandardVector()
    {
        // ISO14443-3 example: the CRC_A of 00 00 is 1EA0 (sent A0 1E).
        Assert.Equal(0x1EA0, HfSniff.CrcA([0x00, 0x00]));
        Assert.Equal(WithCrc(0x50, 0x00)[2..], new byte[] { 0x57, 0xCD });
    }

    private static byte[] CryptBytes(ref ChameLab.Crypto.Crypto1State state, ReadOnlySpan<byte> plain)
    {
        var cipher = new byte[plain.Length];
        for (var i = 0; i < plain.Length; i++)
            cipher[i] = (byte)(plain[i] ^ ChameLab.Crypto.Crypto1.Crypto1Byte(ref state));
        return cipher;
    }

    private static byte CryptNibble(ref ChameLab.Crypto.Crypto1State state, byte nibble)
    {
        byte enc = 0;
        for (var bit = 0; bit < 4; bit++)
            enc |= (byte)(((ChameLab.Crypto.Crypto1.Crypto1Bit(ref state) ^ (nibble >> bit)) & 1) << bit);
        return enc;
    }

    private static byte[] WordBe(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    private static (byte[] NtWire, byte[] NrAr, byte[] At, ChameLab.Crypto.Crypto1State State) BuildAuth(
        ulong key, uint uid, uint nt, uint nr, bool nested)
    {
        var state = new ChameLab.Crypto.Crypto1State(key);
        var ntWire = nested
            ? nt ^ ChameLab.Crypto.Crypto1.Crypto1Word(ref state, uid ^ nt)
            : nt;
        if (!nested)
            ChameLab.Crypto.Crypto1.Crypto1Word(ref state, uid ^ nt);
        var nrEnc = nr ^ ChameLab.Crypto.Crypto1.Crypto1Word(ref state, nr);
        var arEnc = ChameLab.Crypto.Crypto1.PrngSuccessor(nt, 64) ^ ChameLab.Crypto.Crypto1.Crypto1Word(ref state);
        var atEnc = ChameLab.Crypto.Crypto1.PrngSuccessor(nt, 96) ^ ChameLab.Crypto.Crypto1.Crypto1Word(ref state);
        return (WordBe(ntWire), [.. WordBe(nrEnc), .. WordBe(arEnc)], WordBe(atEnc), state);
    }

    [Fact]
    public void AnnotatesAndDecryptsReadWriteValueAndHaltWithKnownKey()
    {
        var block5 = Convert.FromHexString("12222222222000000000000000000000");
        var block6 = Convert.FromHexString("AABBCCDDEEFF00112233445566778899");
        var (nt, nrAr, at, state) = BuildAuth(Key, Uid, 0x01200145, 0x11223344, nested: false);
        var wireReadCmd = CryptBytes(ref state, WithCrc(0x30, 5));
        var wireReadData = CryptBytes(ref state, WithCrc(block5));
        var wireWriteCmd = CryptBytes(ref state, WithCrc(0xA0, 6));
        var wireAck1 = CryptNibble(ref state, 0x0A);
        var wireWriteData = CryptBytes(ref state, WithCrc(block6));
        var wireAck2 = CryptNibble(ref state, 0x0A);
        var wireIncCmd = CryptBytes(ref state, WithCrc(0xC1, 6));
        var wireAck3 = CryptNibble(ref state, 0x0A);
        var operand = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(operand, 42);
        var wireOperand = CryptBytes(ref state, WithCrc(operand));
        var wireAck4 = CryptNibble(ref state, 0x0A);
        var wireTransfer = CryptBytes(ref state, WithCrc(0xB0, 6));
        var wireAck5 = CryptNibble(ref state, 0x0A);
        var wireHalt = CryptBytes(ref state, WithCrc(0x50, 0x00));

        List<HfFrame> frames =
        [
            new(HfDirection.Reader, 7, [0x26]),
            new(HfDirection.Card, 16, [0x04, 0x00]),
            new(HfDirection.Reader, 72, WithCrc(0x93, 0x70, 0x12, 0x34, 0x56, 0x78, 0x08)),
            new(HfDirection.Card, 24, WithCrc(0x08)),
            new(HfDirection.Reader, 32, WithCrc(0x60, 4)),
            new(HfDirection.Card, 32, nt),
            new(HfDirection.Reader, 64, nrAr),
            new(HfDirection.Card, 32, at),
            new(HfDirection.Reader, 32, wireReadCmd),
            new(HfDirection.Card, 144, wireReadData),
            new(HfDirection.Reader, 32, wireWriteCmd),
            new(HfDirection.Card, 4, [wireAck1]),
            new(HfDirection.Reader, 144, wireWriteData),
            new(HfDirection.Card, 4, [wireAck2]),
            new(HfDirection.Reader, 32, wireIncCmd),
            new(HfDirection.Card, 4, [wireAck3]),
            new(HfDirection.Reader, 48, wireOperand),
            new(HfDirection.Card, 4, [wireAck4]),
            new(HfDirection.Reader, 32, wireTransfer),
            new(HfDirection.Card, 4, [wireAck5]),
            new(HfDirection.Reader, 32, wireHalt),
        ];

        var encrypted = HfSniff.Annotate(frames);
        Assert.True(encrypted[8].IsEncrypted);
        Assert.True(encrypted[9].IsEncrypted);
        Assert.Equal("Encrypted command (or nested AUTH)", encrypted[8].Label);

        var decrypted = HfSniff.Annotate(frames, [Key]);
        Assert.All(decrypted, f => Assert.False(f.IsEncrypted));
        Assert.Equal(wireReadData, decrypted[9].Frame.Data);
        Assert.StartsWith("Reader answer: nr = 11223344", decrypted[6].Label);
        Assert.StartsWith("Card answer: at =", decrypted[7].Label);
        Assert.Equal("READ block 5", decrypted[8].Label);
        Assert.Equal("Data (16 bytes): 12222222222000000000000000000000", decrypted[9].Label);
        Assert.Equal("WRITE block 6", decrypted[10].Label);
        Assert.Equal("ACK", decrypted[11].Label);
        Assert.Equal("Write data (16 bytes): AABBCCDDEEFF00112233445566778899", decrypted[12].Label);
        Assert.Equal("ACK", decrypted[13].Label);
        Assert.Equal("INCREMENT block 6", decrypted[14].Label);
        Assert.Equal("Value 42 (2A000000)", decrypted[16].Label);
        Assert.Equal("TRANSFER block 6", decrypted[18].Label);
        Assert.Equal("HALT", decrypted[20].Label);
    }

    [Fact]
    public void DecryptsNestedAuthAcrossDifferentSectorKeys()
    {
        const ulong secondKey = 0xD3F7D3F7D3F7UL;
        var sector14Block = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        var (nt1, nrAr1, at1, state1) = BuildAuth(Key, Uid, 0x01200145, 0x11223344, nested: false);
        var nestedAuthCmd = CryptBytes(ref state1, WithCrc(0x61, 56));
        var (nt2Enc, nrAr2, at2, state2) = BuildAuth(secondKey, Uid, 0x55667788, 0x99AABBCC, nested: true);
        var readNestedCmd = CryptBytes(ref state2, WithCrc(0x30, 56));
        var readNestedData = CryptBytes(ref state2, WithCrc(sector14Block));

        List<HfFrame> frames =
        [
            new(HfDirection.Reader, 72, WithCrc(0x93, 0x70, 0x12, 0x34, 0x56, 0x78, 0x08)),
            new(HfDirection.Reader, 32, WithCrc(0x60, 4)),
            new(HfDirection.Card, 32, nt1),
            new(HfDirection.Reader, 64, nrAr1),
            new(HfDirection.Card, 32, at1),
            new(HfDirection.Reader, 32, nestedAuthCmd),
            new(HfDirection.Card, 32, nt2Enc),
            new(HfDirection.Reader, 64, nrAr2),
            new(HfDirection.Card, 32, at2),
            new(HfDirection.Reader, 32, readNestedCmd),
            new(HfDirection.Card, 144, readNestedData),
        ];

        var partial = HfSniff.Annotate(frames, [Key]);
        Assert.Equal("AUTH key B, block 56 (sector 14)", partial[5].Label);
        Assert.True(partial[6].IsEncrypted);
        Assert.True(partial[9].IsEncrypted);

        var full = HfSniff.Annotate(frames, [Key, secondKey]);
        Assert.All(full, f => Assert.False(f.IsEncrypted));
        Assert.Equal("Card nonce nt = 55667788", full[6].Label);
        Assert.Equal("READ block 56", full[9].Label);
        Assert.Equal("Data (16 bytes): 00112233445566778899AABBCCDDEEFF", full[10].Label);
    }
}
