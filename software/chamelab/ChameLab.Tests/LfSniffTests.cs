using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Models;
using Xunit;

namespace ChameLab.Tests;

public class LfSniffTests
{
    private const byte High = 0xC0;
    private const byte Low = 0x90;

    /// <summary>
    /// A capture of <paramref name="bits"/> sent as Manchester (1 = high then low) at RF/<paramref name="clock"/>,
    /// behind the start-up samples the analysis skips; <paramref name="jitter"/> moves every other edge.
    /// </summary>
    private static byte[] Manchester(string bits, int clock, int jitter = 0)
    {
        var samples = new List<byte>(Enumerable.Repeat(High, LfSniff.SettleSamples));
        var half = clock / 2;
        var edge = 0;
        foreach (var bit in bits)
        {
            var first = bit == '1' ? High : Low;
            var second = bit == '1' ? Low : High;
            var shift = edge++ % 2 == 0 ? jitter : -jitter;
            samples.AddRange(Enumerable.Repeat(first, half + shift));
            samples.AddRange(Enumerable.Repeat(second, half - shift));
        }
        return samples.ToArray();
    }

    private const string Pattern = "1111111110010110100101101001011010011010010110100101100110";

    [Fact]
    public void SummarizesLevelsAndGaps()
    {
        var samples = Enumerable.Repeat((byte)0xB0, 300).Concat(Enumerable.Repeat((byte)0x05, 20)).ToArray();
        var s = LfSniff.Summarize(samples);
        Assert.Equal(320, s.SampleCount);
        Assert.Equal(320 * 8, s.DurationUs);
        Assert.Equal(0x05, s.Min);
        Assert.Equal(0xB0, s.Max);
        Assert.Equal((300 * 0xB0 + 20 * 5) / 320, s.Mean);
        Assert.Equal(s.Mean / 2, s.GapThreshold);
        Assert.Equal(20, s.GapCount);
    }

    [Fact]
    public void FlatCarrierHasNoModulationAndDecodesNothing()
    {
        var samples = Enumerable.Repeat((byte)0xB0, 4000).ToArray();
        Assert.Equal(LfModulation.None, LfSniff.DetectModulation(samples).Kind);
        Assert.Empty(LfSniff.DecodeManchester(samples, 64, invert: false).Bits);
    }

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void DetectsManchesterAndItsClock(int clock)
    {
        var m = LfSniff.DetectModulation(Manchester(Pattern, clock));
        Assert.Equal(LfModulation.Manchester, m.Kind);
        Assert.Equal(clock, m.ClockDivisor);
        Assert.Equal(clock / 2, m.RunSamples);
    }

    [Theory]
    [InlineData(32, 0)]
    [InlineData(64, 0)]
    [InlineData(64, 4)]
    public void DecodesManchesterBits(int clock, int jitter)
    {
        var d = LfSniff.DecodeManchester(Manchester(Pattern, clock, jitter), clock, invert: false);
        Assert.Equal(0, d.Errors);
        // The first bit's leading half is merged with the start-up carrier, so it may be lost.
        Assert.EndsWith(d.BitString, Pattern);
        Assert.True(d.Bits.Count >= Pattern.Length - 1);
    }

    [Fact]
    public void InvertDecodesTheComplement()
    {
        var d = LfSniff.DecodeManchester(Manchester(Pattern, 32), 32, invert: true);
        var complement = new string(Pattern.Select(c => c == '1' ? '0' : '1').ToArray());
        Assert.EndsWith(d.BitString, complement);
    }

    [Fact]
    public void WrongClockReportsBreaks()
    {
        var d = LfSniff.DecodeManchester(Manchester(Pattern, 64), 16, invert: false);
        Assert.True(d.Errors > 0 || d.Bits.Count == 0);
    }

    [Fact]
    public void HexPadsTheLastNibble()
    {
        var d = new LfManchesterDecode(64, false, new byte[] { 1, 0, 1, 0, 1, 1 }, 0);
        Assert.Equal("101011", d.BitString);
        Assert.Equal("AC", d.Hex);
    }

    [Fact]
    public void LabDecodesEm410xWithMedianFilterAndRecognizesId()
    {
        var bits = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]);
        var signal = Manchester(bits + bits, 64);
        // Inject narrow 1-sample comparator spikes that median=5 removes.
        for (var i = LfSniff.SettleSamples + 10; i < signal.Length; i += 97)
            signal[i] = (byte)(signal[i] > 160 ? 60 : 250);

        var filtered = LfSniffLab.ApplyFilters(signal, new LfFilterOptions(MedianWindow: 5, HysteresisPercent: 50));
        var res = LfSniffLab.Demodulate(filtered, LfDemodulatorKind.Manchester, 64);
        var hit = Assert.Single(res.Matches, m => m.Protocol == "EM410x");
        Assert.Equal("123456789A", hit.Hex);
    }

    [Fact]
    public void LabDecodesFsk2aPyramidAcrossArbitraryPhase()
    {
        var frame = new byte[] { 0x00, 0x01, 0x01, 0x4A, 0x3E, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01, 0x6B, 0xE3, 0x8C, 0xD6, 0x4A };
        var samples = new List<byte>(Enumerable.Repeat((byte)0x80, LfSniff.SettleSamples + 23)); // 23-sample phase offset
        for (var rep = 0; rep < 3; rep++)
        {
            for (var bitIdx = 0; bitIdx < 128; bitIdx++)
            {
                var bit = (frame[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1;
                var period = bit == 1 ? 10.0 : 8.0;
                for (var s = 0; s < 50; s++)
                    samples.Add((byte)Math.Clamp(160 + (int)(45 * Math.Sin(2 * Math.PI * s / period)), 0, 255));
            }
        }

        var filtered = LfSniffLab.ApplyFilters(samples.ToArray(), new LfFilterOptions(DcBlock: true));
        var res = LfSniffLab.Demodulate(filtered, LfDemodulatorKind.Fsk2a, 50);
        var hit = Assert.Single(res.Matches, m => m.Protocol == "Pyramid");
        Assert.Equal(Convert.ToHexString(frame), hit.Hex);
    }

    [Fact]
    public void LabDecodesPsk1IdteckAcrossPhaseOffset()
    {
        var id = new byte[] { 0x49, 0x44, 0x54, 0x4B, 0x35, 0x1F, 0xBE, 0x4B }; // "IDTK" + payload
        var samples = new List<byte>(Enumerable.Repeat((byte)0x80, LfSniff.SettleSamples + 17));
        for (var rep = 0; rep < 3; rep++)
        {
            for (var bitIdx = 0; bitIdx < 64; bitIdx++)
            {
                var bit = (id[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1;
                for (var s = 0; s < 32; s++)
                    samples.Add((byte)(((s & 1) ^ bit) != 0 ? 160 : 96));
            }
        }

        var filtered = LfSniffLab.ApplyFilters(samples.ToArray(), new LfFilterOptions(DcBlock: true));
        var res = LfSniffLab.Demodulate(filtered, LfDemodulatorKind.Psk1, 32);
        var hit = Assert.Single(res.Matches, m => m.Protocol == "IDTECK");
        Assert.Equal(Convert.ToHexString(id), hit.Hex);
    }

    [Fact]
    public void LabDecodesAskNrzPacWithSpikeClipAndHysteresis()
    {
        var pacBits = BuildPacFrame("1234AB00");
        var samples = new List<byte>(Enumerable.Repeat((byte)0x60, LfSniff.SettleSamples + 11));
        for (var rep = 0; rep < 3; rep++)
        {
            var prev = -1;
            foreach (var b in pacBits)
            {
                for (var s = 0; s < 32; s++)
                {
                    // Simulate ringing spike at transition + normal NRZ levels.
                    if (prev != -1 && b != prev && s < 2)
                        samples.Add(252);
                    else
                        samples.Add((byte)(b == 1 ? 150 : 60));
                }
                prev = b;
            }
        }

        var filtered = LfSniffLab.ApplyFilters(samples.ToArray(),
            new LfFilterOptions(SpikeClip: true, HysteresisPercent: 75, MinPulseSamples: 4));
        var res = LfSniffLab.Demodulate(filtered, LfDemodulatorKind.AskNrz, 32);
        var hit = Assert.Single(res.Matches, m => m.Protocol == "PAC / Stanley");
        Assert.Contains("1234AB00", hit.Summary);
    }

    [Fact]
    public void LabDecodesDiphaseJablotron()
    {
        var uid = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };
        byte sum = 0;
        foreach (var b in uid) sum += b;
        var frame = new byte[] { 0xFF, 0xFF, uid[0], uid[1], uid[2], uid[3], uid[4], (byte)(sum ^ 0x3A) };

        var samples = new List<byte>(Enumerable.Repeat((byte)0x80, LfSniff.SettleSamples));
        var level = 0;
        for (var rep = 0; rep < 3; rep++)
        {
            for (var bitIdx = 0; bitIdx < 64; bitIdx++)
            {
                var bit = (frame[bitIdx >> 3] >> (7 - (bitIdx & 7))) & 1;
                level ^= 1;
                for (var s = 0; s < 32; s++) samples.Add((byte)(level == 1 ? 190 : 90));
                if (bit == 0) level ^= 1; // inverted diphase: mid-bit transition = 0
                for (var s = 0; s < 32; s++) samples.Add((byte)(level == 1 ? 190 : 90));
            }
        }

        var filtered = LfSniffLab.ApplyFilters(samples.ToArray(), new LfFilterOptions());
        var res = LfSniffLab.Demodulate(filtered, LfDemodulatorKind.Diphase, 64);
        var hit = Assert.Single(res.Matches, m => m.Protocol == "Jablotron");
        Assert.Equal("0102030405", hit.Hex);
    }

    [Fact]
    public void DamagedEm410xRepeatDoesNotBecomeElectra()
    {
        var frame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]);
        var damaged = frame.ToCharArray();
        damaged[20] = damaged[20] == '0' ? '1' : '0';
        var stream = frame + new string(damaged) + frame;
        var matches = LfProtocolMatcher.MatchAll(stream.Select(c => (byte)(c - '0')).ToArray());
        Assert.DoesNotContain(matches, m => m.Protocol == "EM410x Electra");
        Assert.Equal(2, Assert.Single(matches, m => m.Protocol == "EM410x").RepeatCount);
    }

    [Fact]
    public void ElectraNeedsARepeatedFullExtendedFrame()
    {
        var frame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]) + new string('0', 64);
        var matches = LfProtocolMatcher.MatchAll((frame + frame).Select(c => (byte)(c - '0')).ToArray());
        var electra = Assert.Single(matches, m => m.Protocol == "EM410x Electra");
        Assert.Equal(LfMatchConfidence.Confirmed, electra.Confidence);
        Assert.Equal(2, electra.RepeatCount);
        Assert.DoesNotContain(matches, m => m.Protocol == "EM410x");
    }

    [Fact]
    public void ManchesterKeepsUnknownCellAndOriginalSamplePositions()
    {
        var frame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]);
        var signal = Manchester(frame + frame, 64);
        Array.Fill(signal, High, LfSniff.SettleSamples + 20 * 64, 64);
        var result = LfSniffLab.Demodulate(LfSniffLab.ApplyFilters(signal, new()), LfDemodulatorKind.Manchester, 64, phase: 0);
        Assert.Equal(128, result.Bits.Count);
        Assert.Equal((byte)2, result.Bits[20]);
        Assert.Equal('?', result.BitString[20]);
        Assert.Equal(LfSniff.SettleSamples + 64 * 64, result.Symbols[64].Start);
        var match = Assert.Single(result.Matches, m => m.Protocol == "EM410x");
        Assert.Equal(64, match.BitOffset);
        Assert.Equal(LfMatchConfidence.Validated, match.Confidence);
        Assert.Equal(result.Symbols[64].Start, Assert.Single(match.Occurrences).Start);
    }

    [Fact]
    public void UnknownBitCannotBeJoinedAwayToMakeAValidFrame()
    {
        var bits = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]).Select(c => (byte)(c - '0')).ToList();
        bits.Insert(30, 2);
        Assert.Empty(LfProtocolMatcher.MatchAll(bits, LfDemodulatorKind.Manchester));
    }

    [Fact]
    public void RepeatConsensusRecoversDifferentDamagedBitsWithoutChangingMeasuredData()
    {
        var frame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]);
        var signal = Manchester(frame + frame + frame + frame, 64);
        for (var repeat = 0; repeat < 4; repeat++)
            Array.Fill(signal, High, LfSniff.SettleSamples + (repeat * 64 + 20 + repeat) * 64, 64);
        var result = LfSniffLab.Demodulate(LfSniffLab.ApplyFilters(signal, new()), LfDemodulatorKind.Manchester, 64, phase: 0);
        Assert.Empty(result.Matches);
        var recovered = LfSniffLab.RecoverRepeats(result, 64);
        Assert.NotNull(recovered);
        Assert.Equal(frame, recovered.Bits);
        Assert.Equal("123456789A", Assert.Single(recovered.Matches).Hex);
        Assert.Contains((byte)2, result.Bits);
    }

    [Fact]
    public void AnalysisSessionRoundTripsSettingsAndRejectsUnsupportedSampleTiming()
    {
        var session = new LfLabSession { Samples = new byte[1024], SelectionStart = 32, SelectionEnd = 900,
            AnalyzeSelection = true, Phase = 7, Filters = new LfFilterOptions(MedianWindow: 5, HysteresisPercent: 75),
            Demodulator = LfDemodulatorKind.AskNrz, Invert = true };
        var decoded = LfLabSession.Decode(session.Encode());
        Assert.Equal(session.Filters, decoded.Filters);
        Assert.Equal(session.Samples, decoded.Samples);
        Assert.Equal(7, decoded.Phase);
        Assert.True(decoded.AnalyzeSelection);
        Assert.Throws<FormatException>(() => LfLabSession.Decode((session with { SamplePeriodUs = 16 }).Encode()));
    }

    [Fact]
    public void PskLabPreservesTheIdFromTheRecordedNearAntennaCapture()
    {
        var raw = System.IO.File.ReadAllBytes(System.IO.Path.Combine(AppContext.BaseDirectory, "Reference", "idteck-near-antenna-adc.bin"));
        var options = new LfFilterOptions(SettleSamples: 1024);
        var result = LfSniffLab.Demodulate(LfSniffLab.ApplyFilters(raw, options), LfDemodulatorKind.Psk1, 32, options: options);
        var match = Assert.Single(result.Matches, m => m.Protocol == "IDTECK");
        Assert.Equal("4944544BBFBBFD07", match.Hex);
        Assert.Equal(LfMatchConfidence.Hypothesis, match.Confidence); // Only one complete recorded period; no invented repeats.
    }

    [Theory]
    [InlineData(0)]
    [InlineData(128)]
    [InlineData(255)]
    public void BlankCarrierNeverProducesARecognizedCard(byte level)
    {
        var raw = Enumerable.Repeat(level, 32768).ToArray();
        Assert.All(LfSniffLab.AutoProbe(raw), candidate => Assert.Empty(candidate.Result.Matches));
    }

    [Fact]
    public void ElectraRepeatsCanBeSeparatedByADamagedFrame()
    {
        var frame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]) + new string('0', 64);
        var bits = (frame + frame + frame).Select(c => (byte)(c - '0')).ToArray();
        bits[128 + 80] = 2; // An undecodable extension in the middle physical period.
        var matches = LfProtocolMatcher.MatchAll(bits, LfDemodulatorKind.Manchester);
        var electra = Assert.Single(matches, m => m.Protocol == "EM410x Electra");
        Assert.Equal(new[] { 0, 256 }, electra.BitOffsets);
        Assert.Equal(LfMatchConfidence.Confirmed, electra.Confidence);
        Assert.DoesNotContain(matches, m => m.Protocol == "EM410x");
    }

    [Fact]
    public void DifferentElectraExtensionsDoNotConfirmEachOther()
    {
        var baseFrame = BuildEm410xFrame([0x12, 0x34, 0x56, 0x78, 0x9A]);
        var stream = baseFrame + new string('0', 64) + baseFrame + new string('1', 64);
        var matches = LfProtocolMatcher.MatchAll(stream.Select(c => (byte)(c - '0')).ToArray(), LfDemodulatorKind.Manchester);
        Assert.DoesNotContain(matches, m => m.Protocol == "EM410x Electra");
        Assert.Single(matches, m => m.Protocol == "EM410x");
    }

    private static string BuildEm410xFrame(byte[] uid)
    {
        var sb = new System.Text.StringBuilder("111111111");
        var col = 0;
        for (var i = 0; i < 10; i++)
        {
            var nib = (i % 2 == 0) ? (uid[i >> 1] >> 4) & 0xF : uid[i >> 1] & 0xF;
            col ^= nib;
            var ones = 0;
            for (var b = 3; b >= 0; b--)
            {
                var bit = (nib >> b) & 1;
                sb.Append(bit);
                ones += bit;
            }
            sb.Append(ones & 1);
        }
        for (var b = 3; b >= 0; b--) sb.Append((col >> b) & 1);
        sb.Append('0');
        return sb.ToString();
    }

    private static List<byte> BuildPacFrame(string cardId)
    {
        var payload = new byte[12];
        payload[0] = 0x02;
        payload[1] = (byte)'2';
        payload[2] = (byte)'0';
        byte xor = 0;
        for (var i = 0; i < 8; i++)
        {
            payload[3 + i] = (byte)cardId[i];
            xor ^= payload[3 + i];
        }
        payload[11] = xor;

        var bits = new List<byte>(128);
        for (var i = 0; i < 8; i++) bits.Add(1);
        foreach (var ch in payload)
        {
            bits.Add(0);
            var ones = 0;
            for (var b = 0; b < 7; b++)
            {
                var bit = (byte)((ch >> b) & 1);
                bits.Add(bit);
                ones += bit;
            }
            bits.Add((byte)((ones & 1) == 0 ? 1 : 0));
            bits.Add(1);
        }
        return bits;
    }
}
