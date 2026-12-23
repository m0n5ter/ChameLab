using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace ChameLab.Models;

public enum LfDemodulatorKind
{
    Manchester,
    Diphase,
    AskNrz,
    Fsk2a,
    Psk1,
}

public sealed record LfFilterOptions(
    int SettleSamples = LfSniff.SettleSamples,
    int MedianWindow = 1,
    bool DcBlock = false,
    bool SpikeClip = false,
    int HysteresisPercent = 0,
    int MinPulseSamples = 0,
    int? ThresholdOverride = null);

public sealed record LfFilteredCapture(
    byte[] Samples,
    int Threshold,
    int LowThreshold,
    int HighThreshold,
    int GapThreshold,
    int Min,
    int Max,
    int Mean);

public sealed record LfPhaseCandidate(
    int Phase,
    int BitCount,
    int Errors,
    double Score,
    int MatchCount);

public enum LfMatchConfidence { Hypothesis, Validated, Confirmed }

/// <summary>Half-open range in the original capture. Value 2 denotes an unknown bit.</summary>
public sealed record LfBitSpan(int Start, int End, byte Value);

public sealed record LfProtocolMatch(
    string Protocol,
    string Summary,
    string Hex,
    int BitOffset,
    bool Inverted)
{
    public int FrameBitCount { get; init; } = 64;
    public IReadOnlyList<int> BitOffsets { get; init; } = [];
    public IReadOnlyList<LfBitSpan> Occurrences { get; init; } = [];
    public int RepeatCount => BitOffsets.Count;
    public LfMatchConfidence Confidence { get; init; }
    public bool HasChecksum { get; init; }
}

public sealed record LfDemodulationResult(
    LfDemodulatorKind Kind,
    int ClockDivisor,
    int Phase,
    bool Invert,
    IReadOnlyList<byte> Bits,
    int Errors,
    double Score,
    IReadOnlyList<LfPhaseCandidate> PhaseRanking,
    IReadOnlyList<LfProtocolMatch> Matches)
{
    public IReadOnlyList<LfBitSpan> Symbols { get; init; } = [];
    public byte[] DecisionSamples { get; init; } = [];
    public bool UsesEdgeTiming { get; init; }
    public double ErrorRate => Bits.Count == 0 ? 1 : (double)Errors / Bits.Count;
    public string BitString => string.Concat(Bits.Select(b => b < 2 ? (char)('0' + b) : '?'));

    public string Hex
    {
        get
        {
            var sb = new StringBuilder((Bits.Count + 3) / 4);
            for (var i = 0; i < Bits.Count; i += 4)
            {
                var nibble = 0;
                var unknown = false;
                for (var j = 0; j < 4; j++)
                {
                    var bit = i + j < Bits.Count ? Bits[i + j] : (byte)0;
                    unknown |= bit > 1;
                    nibble = (nibble << 1) | (bit & 1);
                }
                sb.Append(unknown ? '?' : "0123456789ABCDEF"[nibble]);
            }
            return sb.ToString();
        }
    }
}

public sealed record LfConsensusResult(int Periods, string Bits, IReadOnlyList<LfProtocolMatch> Matches);

public sealed record LfLabPresetMatch(
    LfDemodulatorKind Kind,
    int ClockDivisor,
    int Phase,
    bool Invert,
    LfFilterOptions Filters,
    LfDemodulationResult Result);

/// <summary>
/// Offline LF signal processing & demodulation lab matching the firmware's ASK/Manchester,
/// Diphase, NRZ, FSK2a and PSK1 readers, with configurable filters, phase sweep and
/// protocol recognition.
/// </summary>
public static class LfSniffLab
{
    public static readonly IReadOnlyList<int> MedianWindows = [1, 3, 5, 11, 21];
    public static readonly IReadOnlyList<int> HysteresisOptions = [0, 50, 75, 90];
    public static readonly IReadOnlyList<int> MinPulseOptions = [0, 2, 4, 8, 16];

    public static LfFilteredCapture ApplyFilters(ReadOnlySpan<byte> raw, LfFilterOptions options, CancellationToken ct = default)
    {
        if (raw.IsEmpty)
            return new LfFilteredCapture([], 0, 0, 0, 0, 0, 0, 0);

        ct.ThrowIfCancellationRequested();
        var buf = raw.ToArray();
        var settle = Math.Clamp(options.SettleSamples, 0, Math.Max(0, buf.Length - 1));

        if (options.SpikeClip)
            ApplySpikeClip(buf, settle);

        if (options.MedianWindow > 1)
            buf = ApplyMedian(buf, Math.Clamp(options.MedianWindow, 1, 21) | 1, ct);

        if (options.DcBlock)
            ApplyDcBlock(buf, settle);

        int min = 255, max = 0;
        long total = 0;
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        for (var i = settle; i < buf.Length; i++)
        {
            var v = buf[i];
            if (v < min) min = v;
            if (v > max) max = v;
            total += v;
            histogram[v]++;
        }
        var count = Math.Max(1, buf.Length - settle);
        var mean = (int)(total / count);
        var (signalLow, signalHigh) = EstimateSignalLevels(histogram, count);
        var threshold = options.ThresholdOverride is { } ov ? Math.Clamp(ov, 0, 255) : (signalLow + signalHigh) / 2;

        var hyst = Math.Clamp(options.HysteresisPercent, 0, 95);
        int low, high;
        if (hyst == 0)
        {
            low = high = threshold;
        }
        else if (options.ThresholdOverride is not null)
        {
            var halfBand = Math.Max(1, (signalHigh - signalLow) * hyst / 200);
            low = Math.Clamp(threshold - halfBand, 0, threshold);
            high = Math.Clamp(threshold + halfBand, threshold, 255);
        }
        else
        {
            var range = signalHigh - signalLow;
            high = Math.Clamp(signalLow + range * hyst / 100, threshold, 255);
            low = Math.Clamp(signalLow + range * (100 - hyst) / 100, 0, threshold);
            if (low > high) (low, high) = (high, low);
        }

        var gapThreshold = mean / 2;
        return new LfFilteredCapture(buf, threshold, low, high, gapThreshold, min, max, mean);
    }

    public static LfDemodulationResult Demodulate(
        LfFilteredCapture capture,
        LfDemodulatorKind kind,
        int clockDivisor,
        int? phase = null,
        bool invert = false,
        LfFilterOptions? options = null, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        options ??= new LfFilterOptions();
        clockDivisor = Math.Clamp(clockDivisor, 4, 256);
        var settle = Math.Clamp(options.SettleSamples, 0, Math.Max(0, capture.Samples.Length - 1));
        var span = capture.Samples.AsSpan(settle);
        if (span.Length < clockDivisor)
            return new LfDemodulationResult(kind, clockDivisor, 0, invert, [], 0, 0, [], []);

        var result = kind switch
        {
            LfDemodulatorKind.Manchester => DemodulateManchester(span, capture, clockDivisor, phase, invert, options.MinPulseSamples, ct),
            LfDemodulatorKind.Diphase => DemodulateDiphase(span, capture, clockDivisor, phase, invert, options.MinPulseSamples, ct),
            LfDemodulatorKind.AskNrz => DemodulateNrz(span, capture, clockDivisor, phase, invert, options.MinPulseSamples, ct),
            LfDemodulatorKind.Fsk2a => DemodulateFsk2a(span, capture.Mean, clockDivisor, phase, invert, ct),
            LfDemodulatorKind.Psk1 => DemodulatePsk1(span, clockDivisor, phase, invert, ct),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var offset = settle;
        var symbols = result.Symbols.Select(bit => bit with { Start = bit.Start + offset, End = bit.End + offset }).ToList();
        var matches = result.Matches.Select(m => m with
        {
            Occurrences = m.BitOffsets.Where(i => i + m.FrameBitCount <= symbols.Count)
                .Select(i => new LfBitSpan(symbols[i].Start, symbols[i + m.FrameBitCount - 1].End, 0)).ToList(),
        }).ToList();
        var decisions = Enumerable.Repeat((byte)128, capture.Samples.Length).ToArray();
        result.DecisionSamples.CopyTo(decisions, settle);
        return result with { Symbols = symbols, Matches = matches, DecisionSamples = decisions };
    }

    /// <summary>
    /// Scans the capture across all supported modulations, standard LF clocks, and relevant filter presets,
    /// returning candidates ordered by protocol hits and signal quality.
    /// </summary>
    public static IReadOnlyList<LfLabPresetMatch> AutoProbe(ReadOnlySpan<byte> raw, int settleSamples = LfSniff.SettleSamples, CancellationToken ct = default)
    {
        settleSamples = Math.Clamp(settleSamples, 0, raw.Length);
        if (raw.Length - settleSamples <= 64) return [];

        var results = new List<LfLabPresetMatch>();
        var filterConfigs = new[]
        {
            new LfFilterOptions(SettleSamples: settleSamples, MedianWindow: 1, DcBlock: false, SpikeClip: false, HysteresisPercent: 0, MinPulseSamples: 0),
            new LfFilterOptions(SettleSamples: settleSamples, MedianWindow: 5, DcBlock: false, SpikeClip: false, HysteresisPercent: 50, MinPulseSamples: 2),
            new LfFilterOptions(SettleSamples: settleSamples, MedianWindow: 1, DcBlock: false, SpikeClip: true, HysteresisPercent: 75, MinPulseSamples: 4),
            new LfFilterOptions(SettleSamples: settleSamples, MedianWindow: 1, DcBlock: true, SpikeClip: false, HysteresisPercent: 0, MinPulseSamples: 0),
        };

        var filtered = new (LfFilterOptions Options, LfFilteredCapture Capture)[filterConfigs.Length];
        for (var i = 0; i < filterConfigs.Length; i++)
            filtered[i] = (filterConfigs[i], ApplyFilters(raw, filterConfigs[i], ct));

        void TryAdd(LfDemodulatorKind kind, int clock, int filterIdx)
        {
            ct.ThrowIfCancellationRequested();
            var (opts, cap) = filtered[filterIdx];
            var res = Demodulate(cap, kind, clock, phase: null, invert: false, opts, ct);
            if (res.Bits.Count < 16) return;
            results.Add(new LfLabPresetMatch(kind, clock, res.Phase, res.Invert, opts, res));
        }

        foreach (var clock in new[] { 16, 32, 64 })
        {
            TryAdd(LfDemodulatorKind.Manchester, clock, 0);
            TryAdd(LfDemodulatorKind.Manchester, clock, 1);
        }
        Span<int> histogram = stackalloc int[256];
        histogram.Clear();
        foreach (var sample in raw[settleSamples..]) histogram[sample]++;
        var (signalLow, signalHigh) = EstimateSignalLevels(histogram, raw.Length - settleSamples);
        var thresholds = new[] { 10, 25, 50, 75, 90 }
            .Select(percent => signalLow + (signalHigh - signalLow) * percent / 100).Distinct();
        foreach (var threshold in thresholds)
            foreach (var hysteresis in new[] { 0, 25, 50 })
            {
                ct.ThrowIfCancellationRequested();
                var opts = new LfFilterOptions(SettleSamples: settleSamples,
                    HysteresisPercent: hysteresis, ThresholdOverride: threshold);
                var cap = ApplyFilters(raw, opts, ct);
                foreach (var clock in new[] { 16, 32, 64 })
                {
                    var result = Demodulate(cap, LfDemodulatorKind.Manchester, clock, options: opts, ct: ct);
                    if (result.Bits.Count >= 16)
                        results.Add(new LfLabPresetMatch(LfDemodulatorKind.Manchester, clock,
                            result.Phase, result.Invert, opts, result));
                }
            }

        foreach (var clock in new[] { 32, 64 })
            TryAdd(LfDemodulatorKind.Diphase, clock, 0);

        TryAdd(LfDemodulatorKind.AskNrz, 32, 2);
        TryAdd(LfDemodulatorKind.AskNrz, 32, 1);
        TryAdd(LfDemodulatorKind.AskNrz, 64, 2);

        foreach (var clock in new[] { 50, 64 })
            TryAdd(LfDemodulatorKind.Fsk2a, clock, 3);

        TryAdd(LfDemodulatorKind.Psk1, 32, 3);

        return results
            .OrderByDescending(r => r.Result.Score)
            .DistinctBy(r => $"{r.Kind}:{r.ClockDivisor}:{string.Join(',', r.Result.Matches.Select(m => m.Protocol + m.Hex))}")
            .ToList();
    }

    /// <summary>Votes by physical sample position; reconstructed bits remain separate from measured frames.</summary>
    public static LfConsensusResult? RecoverRepeats(LfDemodulationResult result, int frameBits)
    {
        if (frameBits is < 32 or > 256 || result.Symbols.Count == 0) return null;
        var period = frameBits * result.ClockDivisor;
        var start = result.Symbols[0].Start;
        var end = result.Symbols[^1].End;
        var anchor = result.Matches.FirstOrDefault(m => m.FrameBitCount == frameBits)?.Occurrences.FirstOrDefault()?.Start ?? start;
        anchor -= (anchor - start) / period * period;
        var frames = (end - anchor) / period;
        if (frames < 3) return null;
        var bits = new byte[frameBits];
        for (var b = 0; b < frameBits; b++)
        {
            int zeros = 0, ones = 0;
            for (var f = 0; f < frames; f++)
            {
                var center = anchor + f * period + (b + 0.5) * result.ClockDivisor;
                // Binary search supports irregular edge-timed symbols and explicit error spans.
                int lo = 0, hi = result.Symbols.Count;
                while (lo < hi)
                {
                    var mid = (lo + hi) / 2;
                    if (result.Symbols[mid].End <= center) lo = mid + 1; else hi = mid;
                }
                if (lo >= result.Symbols.Count) continue;
                var symbol = result.Symbols[lo];
                if (symbol.Start > center || symbol.End - symbol.Start > result.ClockDivisor * 1.5) continue;
                if (symbol.Value == 0) zeros++;
                if (symbol.Value == 1) ones++;
            }
            bits[b] = ones * 2 > frames ? (byte)1 : zeros * 2 > frames ? (byte)0 : (byte)2;
        }
        return new LfConsensusResult(frames, string.Concat(bits.Select(b => b < 2 ? (char)('0' + b) : '?')),
            LfProtocolMatcher.MatchAll(bits, result.Kind));
    }

    // ---- Filters -----------------------------------------------------------

    /// <summary>
    /// Estimate the two envelope levels from a trimmed amplitude histogram. The split maximizes
    /// between-class variance; separate cluster centers avoid weighting the threshold by the high/low duty cycle.
    /// Trimming isolated tails keeps a few ADC spikes from defining the entire threshold range.
    /// </summary>
    private static (int Low, int High) EstimateSignalLevels(ReadOnlySpan<int> histogram, int count)
    {
        var low = -1;
        var high = -1;
        var seen = 0;
        for (var value = 0; value < 256; value++)
        {
            seen += histogram[value];
            if (low < 0 && seen > count * 5 / 100) low = value;
            if (high < 0 && seen > count * 95 / 100) high = value;
        }
        if (high <= low) return (low, low);
        Span<int> trimmed = stackalloc int[256];
        trimmed.Clear();
        long total = 0;
        for (var value = 0; value < 256; value++)
        {
            var clipped = Math.Clamp(value, low, high);
            trimmed[clipped] += histogram[value];
            total += (long)clipped * histogram[value];
        }
        var leftCount = 0;
        long leftSum = 0;
        var bestScore = -1.0;
        var centers = (Low: low, High: high);
        for (var value = low; value < high; value++)
        {
            leftCount += trimmed[value];
            leftSum += (long)value * trimmed[value];
            var rightCount = count - leftCount;
            if (leftCount == 0 || rightCount == 0) continue;
            var difference = (double)total * leftCount - (double)leftSum * count;
            var score = difference * difference / ((double)leftCount * rightCount);
            if (score <= bestScore) continue;
            bestScore = score;
            centers = ((int)(leftSum / leftCount), (int)((total - leftSum) / rightCount));
        }
        return centers;
    }

    private static void ApplySpikeClip(byte[] buf, int settle)
    {
        var len = buf.Length - settle;
        if (len < 16) return;
        var hist = new int[256];
        for (var i = settle; i < buf.Length; i++) hist[buf[i]]++;

        int p10 = 0, p90 = 255;
        int seen = 0, t10 = len / 10, t90 = len * 9 / 10;
        for (var v = 0; v < 256; v++)
        {
            seen += hist[v];
            if (seen <= t10) p10 = v;
            if (seen <= t90) p90 = v;
        }
        var cap = Math.Clamp(p90 + Math.Max(8, (p90 - p10) / 2), p90, 255);
        for (var i = 0; i < buf.Length; i++)
            if (buf[i] > cap) buf[i] = (byte)cap;
    }

    private static byte[] ApplyMedian(byte[] src, int window, CancellationToken ct)
    {
        var dst = new byte[src.Length];
        var half = window / 2;
        Span<byte> buf = stackalloc byte[window];
        for (var i = 0; i < src.Length; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            for (var k = 0; k < window; k++)
            {
                var idx = Math.Clamp(i + k - half, 0, src.Length - 1);
                buf[k] = src[idx];
            }
            buf.Sort();
            dst[i] = buf[half];
        }
        return dst;
    }

    private static void ApplyDcBlock(byte[] buf, int settle)
    {
        if (buf.Length == 0) return;
        double dc = buf[settle];
        for (var i = 0; i < buf.Length; i++)
        {
            double x = buf[i];
            dc += (x - dc) * (1.0 / 64.0);
            buf[i] = (byte)Math.Clamp((int)Math.Round(128.0 + (x - dc)), 0, 255);
        }
    }

    private static byte[] SliceLevels(ReadOnlySpan<byte> samples, int low, int high, bool invert, int minPulse)
    {
        var levels = new byte[samples.Length];
        if (samples.IsEmpty) return levels;

        var state = samples[0] > high ? (byte)1 : (byte)0;
        for (var i = 0; i < samples.Length; i++)
        {
            var s = samples[i];
            if (s > high) state = 1;
            else if (s < low) state = 0;
            levels[i] = (byte)(invert ? state ^ 1 : state);
        }

        if (minPulse <= 1) return levels;

        // Suppress short glitches (shorter than minPulse) by merging them into neighbors.
        var pos = 0;
        while (pos < levels.Length)
        {
            var val = levels[pos];
            var end = pos + 1;
            while (end < levels.Length && levels[end] == val) end++;
            if (end - pos < minPulse && pos > 0 && end < levels.Length)
            {
                var fill = levels[pos - 1];
                for (var k = pos; k < end; k++) levels[k] = fill;
            }
            pos = end;
        }
        return levels;
    }

    // ---- Demodulators ------------------------------------------------------

    private static LfDemodulationResult DemodulateManchester(
        ReadOnlySpan<byte> span, LfFilteredCapture capture, int clock, int? forcedPhase, bool invert, int minPulse, CancellationToken ct)
    {
        var levels = SliceLevels(span, capture.LowThreshold, capture.HighThreshold, invert, minPulse);
        var sums = new int[levels.Length + 1];
        for (var i = 0; i < levels.Length; i++) sums[i + 1] = sums[i] + levels[i];
        (List<byte> Bits, int Errors, double Score) Eval(int phase)
        {
            var bits = new List<byte>();
            var errors = 0;
            for (var start = phase; start + clock <= levels.Length; start += clock)
            {
                var half = clock / 2;
                var ones0 = sums[start + half] - sums[start];
                var ones1 = sums[start + clock] - sums[start + half];
                var a = ones0 * 2 >= half ? (byte)1 : (byte)0;
                var b = ones1 * 2 >= clock - half ? (byte)1 : (byte)0;
                if (a == b) { bits.Add(2); errors++; }
                else bits.Add(a);
            }
            return (bits, errors, bits.Count == 0 ? 0 : 1.0 - (double)errors / bits.Count);
        }
        var grid = EvaluatePhaseSweep(LfDemodulatorKind.Manchester, clock, forcedPhase, invert, Eval, ct);
        if (forcedPhase is not null) return grid with { DecisionSamples = ToDisplayLevels(levels) };
        var native = DemodulateManchesterIntervals(levels, sums, clock, invert, grid.PhaseRanking, ct);
        if (native is not null && native.Score > grid.Score) grid = native;

        // Preserve acquisition positions and explicit separators when edge timing resynchronizes.
        var halves = new List<(byte Value, int Start, int End)>();
        var bits = new List<byte>();
        var symbols = new List<LfBitSpan>();
        void Flush()
        {
            var bad0 = 0;
            var bad1 = 0;
            for (var i = 0; i + 1 < halves.Count; i += 2) if (halves[i].Value == halves[i + 1].Value) bad0++;
            for (var i = 1; i + 1 < halves.Count; i += 2) if (halves[i].Value == halves[i + 1].Value) bad1++;
            for (var i = bad1 < bad0 ? 1 : 0; i + 1 < halves.Count; i += 2)
            {
                var bit = halves[i].Value == halves[i + 1].Value ? (byte)2 : halves[i].Value;
                bits.Add(bit);
                symbols.Add(new LfBitSpan(halves[i].Start, halves[i + 1].End, bit));
            }
            halves.Clear();
        }
        for (var start = 0; start < levels.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var end = start + 1;
            while (end < levels.Length && levels[end] == levels[start]) end++;
            var half = clock / 2.0;
            var units = (int)Math.Round((end - start) / half);
            if (start == 0 || units is not (1 or 2) || Math.Abs(end - start - units * half) > half / 3 + 1)
            {
                Flush();
                bits.Add(2);
                symbols.Add(new LfBitSpan(start, end, 2));
            }
            else
                for (var u = 0; u < units; u++)
                    halves.Add((levels[start], start + (end - start) * u / units, start + (end - start) * (u + 1) / units));
            start = end;
        }
        Flush();
        var errors = bits.Count(b => b > 1);
        var matches = LfProtocolMatcher.MatchAll(bits, LfDemodulatorKind.Manchester);
        var score = EvidenceScore(matches, bits.Count == 0 ? 0 : 1.0 - (double)errors / bits.Count);
        return score > grid.Score
            ? new LfDemodulationResult(LfDemodulatorKind.Manchester, clock, -1, invert, bits, errors, score, grid.PhaseRanking, matches)
                { Symbols = symbols, UsesEdgeTiming = true, DecisionSamples = ToDisplayLevels(levels) }
            : grid.DecisionSamples.Length > 0 ? grid : grid with { DecisionSamples = ToDisplayLevels(levels) };
    }

    /// <summary>
    /// Firmware-style half-bit synchronization and rising-edge interval decoder. A causal binary
    /// median estimates phase only; votes use the original levels, with the filter delay removed.
    /// Invalid intervals retain explicit physical gaps rather than joining damaged frames.
    /// </summary>
    private static LfDemodulationResult? DemodulateManchesterIntervals(byte[] levels, int[] sums, int clock,
        bool invert, IReadOnlyList<LfPhaseCandidate> ranking, CancellationToken ct)
    {
        if (clock % 2 != 0) return null;
        // Keep physical cell boundaries unchanged when the user inverts the decoded bits.
        if (invert)
        {
            levels = levels.Select(v => (byte)(v ^ 1)).ToArray();
            var normalSums = new int[sums.Length];
            for (var i = 0; i < sums.Length; i++) normalSums[i] = i - sums[i];
            sums = normalSums;
        }
        var half = clock / 2;
        var window = Math.Min(21, clock / 3) | 1;
        var delay = window / 2;
        var histogram = new int[half];
        var ones = 0;
        var previous = false;
        for (var i = 0; i < levels.Length; i++)
        {
            ones += levels[i];
            if (i >= window) ones -= levels[i - window];
            var level = ones >= window / 2 + 1;
            if (level != previous && i >= Math.Min(clock * 8, levels.Length / 8))
                histogram[(i - delay + half) % half]++;
            previous = level;
        }
        LfDemodulationResult? best = null;
        foreach (var phase in Enumerable.Range(0, half).OrderByDescending(p => histogram[p]).Take(4))
        {
            ct.ThrowIfCancellationRequested();
            if (histogram[phase] == 0) continue;
            var rising = new List<int>();
            var decisions = (byte[])levels.Clone();
            previous = false;
            for (var edge = phase; edge + half <= levels.Length; edge += half)
            {
                var votes = sums[edge + half] - sums[edge];
                var level = votes * 2 == half ? previous : votes * 2 > half;
                Array.Fill(decisions, level ? (byte)1 : (byte)0, edge, half);
                if (level && !previous) rising.Add(edge);
                previous = level;
            }
            foreach (var initialSync in new[] { true, false })
            {
                var bits = new List<byte>();
                var symbols = new List<LfBitSpan>();
                var sync = initialSync;
                var end = 0;
                void Gap(int to)
                {
                    to = Math.Min(to, levels.Length);
                    if (to <= end) return;
                    if (symbols.Count > 0 && symbols[^1].Value == 2)
                        symbols[^1] = symbols[^1] with { End = to };
                    else { bits.Add(2); symbols.Add(new LfBitSpan(end, to, 2)); }
                    end = to;
                }
                for (var i = 1; i < rising.Count; i++)
                {
                    var units = (rising[i] - rising[i - 1]) / half;
                    int count;
                    byte first;
                    if (sync && units == 2) { count = 1; first = 0; }
                    else if (units == 2) { count = 1; first = 1; }
                    else if (sync && units == 3) { count = 1; first = 1; sync = false; }
                    else if (units == 3) { count = 2; first = 1; sync = true; }
                    else if (sync && units == 4) { count = 2; first = 1; }
                    else { Gap(rising[i]); sync = true; continue; }
                    var stop = rising[i] + (sync ? half : 0);
                    var start = stop - count * clock;
                    if (start < end || start < 0 || stop > levels.Length) continue;
                    Gap(start);
                    for (var b = 0; b < count; b++)
                    {
                        var bit = (byte)((b == 0 ? first : 0) ^ (invert ? 1 : 0));
                        bits.Add(bit);
                        symbols.Add(new LfBitSpan(start + b * clock, start + (b + 1) * clock, bit));
                    }
                    end = stop;
                }
                if (bits.Count < 16) continue;
                var errors = bits.Count(b => b > 1);
                var matches = LfProtocolMatcher.MatchAll(bits, LfDemodulatorKind.Manchester);
                var score = EvidenceScore(matches, 1.0 - (double)errors / bits.Count);
                if (best is not null && score <= best.Score) continue;
                best = new LfDemodulationResult(LfDemodulatorKind.Manchester, clock, -1, invert,
                    bits, errors, score, ranking, matches)
                {
                    Symbols = symbols, UsesEdgeTiming = true,
                    DecisionSamples = ToDisplayLevels(invert ? decisions.Select(v => (byte)(v ^ 1)).ToArray() : decisions),
                };
            }
        }
        return best;
    }

    private static byte[] ToDisplayLevels(byte[] levels) => levels.Select(v => v == 0 ? (byte)48 : (byte)208).ToArray();

    private static double EvidenceScore(IReadOnlyList<LfProtocolMatch> matches, double quality) =>
        // A confirmed extended format takes precedence over more repeats of its compatible base frame.
        // Electra's extension has no checksum; the specificity bonus only applies after full-frame repeats agree.
        matches.Select(m => (int)m.Confidence * 1000.0 + (m.HasChecksum ? 100.0 : 0) +
            (m.Protocol == "EM410x Electra" && m.Confidence == LfMatchConfidence.Confirmed ? 50.0 : 0) + Math.Min(m.RepeatCount, 16))
            .DefaultIfEmpty(0).Max() + Math.Clamp(quality, 0, 1);

    private static LfDemodulationResult DemodulateDiphase(
        ReadOnlySpan<byte> span, LfFilteredCapture capture, int clock, int? forcedPhase, bool invert, int minPulse, CancellationToken ct)
    {
        var levels = SliceLevels(span, capture.LowThreshold, capture.HighThreshold, invert: false, minPulse);
        (List<byte> Bits, int Errors, double Score) Eval(int phase)
        {
            var bits = new List<byte>();
            var errors = 0;
            var previousSecond = -1;
            for (var start = phase; start + clock <= levels.Length; start += clock)
            {
                var half = clock / 2;
                int ones0 = 0, ones1 = 0;
                for (var i = 0; i < half; i++) ones0 += levels[start + i];
                for (var i = half; i < clock; i++) ones1 += levels[start + i];
                var first = ones0 * 2 >= half ? 1 : 0;
                var second = ones1 * 2 >= clock - half ? 1 : 0;
                var valid = previousSecond < 0 || first != previousSecond;
                if (!valid) errors++;
                // Inverted diphase: a mid-bit transition encodes 0.
                var bit = (byte)((first != second ? 0 : 1) ^ (invert ? 1 : 0));
                bits.Add(valid ? bit : (byte)2);
                previousSecond = second;
            }
            return (bits, errors, bits.Count == 0 ? 0 : 1.0 - (double)errors / bits.Count);
        }

        return EvaluatePhaseSweep(LfDemodulatorKind.Diphase, clock, forcedPhase, invert, Eval, ct) with { DecisionSamples = ToDisplayLevels(levels) };
    }

    private static LfDemodulationResult DemodulateNrz(
        ReadOnlySpan<byte> span, LfFilteredCapture capture, int clock, int? forcedPhase, bool invert, int minPulse, CancellationToken ct)
    {
        var levels = SliceLevels(span, capture.LowThreshold, capture.HighThreshold, invert, minPulse);

        (List<byte> Bits, int Errors, double Score) Eval(int phase)
        {
            // Sample at the center of each clock-sized bit starting from phase.
            var count = (levels.Length - phase) / clock;
            if (count <= 0) return ([], 0, 0);
            var bits = new List<byte>(count);
            var errors = 0;
            for (var b = 0; b < count; b++)
            {
                var start = phase + b * clock;
                var ones = 0;
                for (var i = 0; i < clock; i++) ones += levels[start + i];
                // Count ambiguous/split bit cells as soft errors for phase ranking.
                var margin = Math.Abs(ones * 2 - clock);
                if (margin < clock / 3) errors++;
                bits.Add(margin < clock / 3 ? (byte)2 : ones * 2 >= clock ? (byte)1 : (byte)0);
            }
            var score = bits.Count == 0 ? 0 : 1.0 - (double)errors / bits.Count;
            return (bits, errors, score);
        }

        return EvaluatePhaseSweep(LfDemodulatorKind.AskNrz, clock, forcedPhase, invert, Eval, ct) with { DecisionSamples = ToDisplayLevels(levels) };
    }

    private static LfDemodulationResult DemodulateFsk2a(
        ReadOnlySpan<byte> span, int mean, int clock, int? forcedPhase, bool invert, CancellationToken ct)
    {
        // Precompute prefix sums against fc/8 and fc/10 tones so every phase evaluates in O(N/clock).
        var n = span.Length;
        var c8 = new double[n + 1];
        var s8 = new double[n + 1];
        var c10 = new double[n + 1];
        var s10 = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            var x = span[i] - (double)mean;
            var a8 = 2.0 * Math.PI * i / 8.0;
            var a10 = 2.0 * Math.PI * i / 10.0;
            c8[i + 1] = c8[i] + x * Math.Cos(a8);
            s8[i + 1] = s8[i] + x * Math.Sin(a8);
            c10[i + 1] = c10[i] + x * Math.Cos(a10);
            s10[i + 1] = s10[i] + x * Math.Sin(a10);
        }

        (List<byte> Bits, int Errors, double Score) Eval(int phase)
        {
            var count = (n - phase) / clock;
            if (count <= 0) return ([], 0, 0);
            var bits = new List<byte>(count);
            double totalConfidence = 0;
            var weak = 0;
            for (var b = 0; b < count; b++)
            {
                var i0 = phase + b * clock;
                var i1 = i0 + clock;
                var r8 = c8[i1] - c8[i0];
                var im8 = s8[i1] - s8[i0];
                var r10 = c10[i1] - c10[i0];
                var im10 = s10[i1] - s10[i0];
                var p8 = r8 * r8 + im8 * im8;
                var p10 = r10 * r10 + im10 * im10;
                var sum = p8 + p10 + 1e-6;
                var conf = Math.Abs(p10 - p8) / sum;
                totalConfidence += conf;
                if (conf < 0.15) weak++;
                var bit = (byte)((p10 > p8 ? 1 : 0) ^ (invert ? 1 : 0));
                bits.Add(conf < 0.15 ? (byte)2 : bit);
            }
            var score = count == 0 ? 0 : totalConfidence / count;
            return (bits, weak, score);
        }

        var result = EvaluatePhaseSweep(LfDemodulatorKind.Fsk2a, clock, forcedPhase, invert, Eval, ct);
        var decisions = Enumerable.Repeat((byte)128, n).ToArray();
        foreach (var bit in result.Symbols)
        {
            var r8 = c8[bit.End] - c8[bit.Start];
            var im8 = s8[bit.End] - s8[bit.Start];
            var r10 = c10[bit.End] - c10[bit.Start];
            var im10 = s10[bit.End] - s10[bit.Start];
            var p8 = r8 * r8 + im8 * im8;
            var p10 = r10 * r10 + im10 * im10;
            var value = (byte)Math.Clamp(128 + 127 * (p10 - p8) / (p10 + p8 + 1e-6) * (invert ? -1 : 1), 0, 255);
            decisions.AsSpan(bit.Start, bit.End - bit.Start).Fill(value);
        }
        return result with { DecisionSamples = decisions };
    }

    private static LfDemodulationResult DemodulatePsk1(
        ReadOnlySpan<byte> span, int clock, int? forcedPhase, bool invert, CancellationToken ct)
    {
        var n = span.Length;
        var alt = new double[n + 1];
        var sum = new double[n + 1];
        for (var i = 0; i < n; i++)
        {
            double x = span[i];
            sum[i + 1] = sum[i] + x;
            alt[i + 1] = alt[i] + ((i & 1) != 0 ? -x : x);
        }

        (List<byte> Bits, int Errors, double Score) Eval(int phase)
        {
            var count = (n - phase) / clock;
            if (count <= 0) return ([], 0, 0);
            var bits = new List<byte>(count);
            double energy = 0;
            var weak = 0;
            for (var b = 0; b < count; b++)
            {
                var i0 = phase + b * clock;
                var i1 = i0 + clock;
                var meanTerm = (clock & 1) != 0 ? (sum[i1] - sum[i0]) / clock : 0.0;
                var corr = (alt[i1] - alt[i0]) - ((i0 & 1) != 0 ? -meanTerm : meanTerm);
                var mag = Math.Abs(corr) / clock;
                energy += mag;
                if (mag < 2.0) weak++;
                var bit = (byte)((corr > 0 ? 1 : 0) ^ (invert ? 1 : 0));
                bits.Add(mag < 2.0 ? (byte)2 : bit);
            }
            var score = count == 0 ? 0 : Math.Clamp(energy / count / 32.0, 0, 1) * (1.0 - (double)weak / count);
            return (bits, weak, score);
        }

        var result = EvaluatePhaseSweep(LfDemodulatorKind.Psk1, clock, forcedPhase, invert, Eval, ct);
        var decisions = Enumerable.Repeat((byte)128, n).ToArray();
        foreach (var bit in result.Symbols)
        {
            var dc = (clock & 1) != 0 ? (sum[bit.End] - sum[bit.Start]) / clock : 0;
            var corr = alt[bit.End] - alt[bit.Start] - ((bit.Start & 1) != 0 ? -dc : dc);
            var value = (byte)Math.Clamp(128 + corr / clock * 3 * (invert ? -1 : 1), 0, 255);
            decisions.AsSpan(bit.Start, bit.End - bit.Start).Fill(value);
        }
        return result with { DecisionSamples = decisions };
    }

    private static LfDemodulationResult EvaluatePhaseSweep(
        LfDemodulatorKind kind,
        int clock,
        int? forcedPhase,
        bool invert,
        Func<int, (List<byte> Bits, int Errors, double Score)> eval, CancellationToken ct)
    {
        var startP = forcedPhase is { } fp ? Math.Clamp(fp, 0, clock - 1) : 0;
        var endP = forcedPhase is not null ? startP + 1 : clock;
        var ranking = new List<LfPhaseCandidate>(endP - startP);
        var bestPhase = startP;
        var bestScore = double.NegativeInfinity;
        List<byte> bestBits = [];
        var bestErrors = 0;
        IReadOnlyList<LfProtocolMatch> bestMatches = [];

        for (var p = startP; p < endP; p++)
        {
            ct.ThrowIfCancellationRequested();
            var (bits, errors, quality) = eval(p);
            var matches = LfProtocolMatcher.MatchAll(bits, kind);
            var score = EvidenceScore(matches, quality);
            ranking.Add(new LfPhaseCandidate(p, bits.Count, errors, score, matches.Count));
            if (score > bestScore)
            {
                bestScore = score;
                bestPhase = p;
                bestBits = bits;
                bestErrors = errors;
                bestMatches = matches;
            }
        }

        ranking.Sort((a, b) => b.Score.CompareTo(a.Score));
        return new LfDemodulationResult(kind, clock, bestPhase, invert,
            bestBits, bestErrors, bestScore, ranking.Take(8).ToList(), bestMatches)
        {
            Symbols = bestBits.Select((bit, i) => new LfBitSpan(bestPhase + i * clock, bestPhase + (i + 1) * clock, bit)).ToList(),
        };
    }
}

/// <summary>
/// Recognizes known LF card frames inside a demodulated bitstream (both normal and inverted).
/// </summary>
public static class LfProtocolMatcher
{
    public static IReadOnlyList<LfProtocolMatch> MatchAll(IReadOnlyList<byte> bits, LfDemodulatorKind? kind = null)
    {
        var found = new List<LfProtocolMatch>();
        for (var start = 0; start < bits.Count;)
        {
            while (start < bits.Count && bits[start] > 1) start++;
            var end = start;
            while (end < bits.Count && bits[end] < 2) end++;
            if (end - start >= 64)
            {
                foreach (var inverted in new[] { false, true })
                {
                    var stream = Enumerable.Range(start, end - start).Select(i => (byte)(bits[i] ^ (inverted ? 1 : 0))).ToArray();
                    void Add(LfProtocolMatch m) => found.Add(m with { BitOffset = m.BitOffset + start });
                    if (kind is null or LfDemodulatorKind.Manchester)
                    { MatchEm410xAndElectra(stream, inverted, Add); MatchViking(stream, inverted, Add); }
                    if (kind is null or LfDemodulatorKind.Diphase) MatchJablotron(stream, inverted, Add);
                    if (kind is null or LfDemodulatorKind.AskNrz) MatchPac(stream, inverted, Add);
                    if (kind is null or LfDemodulatorKind.Fsk2a)
                    { MatchHidProx(stream, inverted, Add); MatchIoProx(stream, inverted, Add); MatchPyramid(stream, inverted, Add); MatchParadox(stream, inverted, Add); }
                    if (kind is null or LfDemodulatorKind.Psk1)
                    { MatchIdteck(stream, inverted, Add); MatchIndala64(stream, inverted, Add); }
                }
            }
            start = end + 1;
        }
        var matches = found.GroupBy(m => (m.Protocol, m.Hex, m.Inverted)).Select(group =>
        {
            var first = group.OrderBy(m => m.BitOffset).First();
            var length = first.Protocol switch { "EM410x Electra" or "PAC / Stanley" or "Pyramid" => 128, "HID Prox" or "Paradox" => 96, _ => 64 };
            var offsets = group.Select(m => m.BitOffset).Distinct().Order().Where(i => (i - first.BitOffset) % length == 0).ToList();
            var checksum = first.Protocol is not ("IDTECK" or "Indala 64") &&
                (first.Protocol != "HID Prox" || first.Summary.StartsWith("H10301", StringComparison.Ordinal));
            return first with
            {
                FrameBitCount = length, BitOffsets = offsets, HasChecksum = checksum,
                Confidence = offsets.Count >= 2 ? LfMatchConfidence.Confirmed : checksum ? LfMatchConfidence.Validated : LfMatchConfidence.Hypothesis,
            };
        }).ToList();
        // Confirm complete extended frames across the whole capture, including separate known segments.
        // A lone different block after an EM410x frame is not enough to identify Electra.
        var confirmedElectra = matches.Where(m => m.Protocol == "EM410x Electra" && m.Confidence == LfMatchConfidence.Confirmed)
            .Select(m => m.Hex[..10]).ToHashSet(StringComparer.Ordinal);
        return matches.Where(m => m.Protocol == "EM410x Electra" ? m.Confidence == LfMatchConfidence.Confirmed :
                m.Protocol != "EM410x" || !confirmedElectra.Contains(m.Hex))
            .OrderByDescending(m => m.Confidence).ThenByDescending(m => m.RepeatCount).ToList();
    }

    private static ulong ReadBits64(byte[] bits, int offset, int count)
    {
        ulong v = 0;
        for (var i = 0; i < count; i++) v = (v << 1) | (bits[offset + i] & 1u);
        return v;
    }

    private static bool TryDecodeEm410x(byte[] bits, int offset, out byte[] uid)
    {
        uid = [];
        if (offset + 64 > bits.Length) return false;
        for (var i = 0; i < 9; i++)
            if (bits[offset + i] != 1) return false;
        if (bits[offset + 63] != 0) return false;

        uid = new byte[5];
        var colParity = 0;
        for (var r = 0; r < 10; r++)
        {
            var row = 0;
            var ones = 0;
            for (var c = 0; c < 4; c++)
            {
                var b = bits[offset + 9 + r * 5 + c] & 1;
                row = (row << 1) | b;
                ones += b;
            }
            var rp = bits[offset + 9 + r * 5 + 4] & 1;
            if (((ones + rp) & 1) != 0) return false;
            colParity ^= row;
            if ((r & 1) == 0) uid[r >> 1] = (byte)(row << 4);
            else uid[r >> 1] |= (byte)row;
        }
        var cp = (int)ReadBits64(bits, offset + 59, 4);
        return cp == colParity;
    }

    private static void MatchEm410xAndElectra(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (!TryDecodeEm410x(bits, i, out var uid)) continue;
            var uidHex = Convert.ToHexString(uid);
            add(new LfProtocolMatch("EM410x", $"ID {uidHex}", uidHex, i, inverted));
            if (i + 128 > bits.Length) continue;
            var base64 = ReadBits64(bits, i, 64);
            var epi64 = ReadBits64(bits, i + 64, 64);
            if (epi64 == base64) continue;
            var electra = new byte[13];
            uid.CopyTo(electra, 0);
            BinaryPrimitives.WriteUInt64BigEndian(electra.AsSpan(5), epi64);
            var hex = Convert.ToHexString(electra);
            // These are candidates. MatchAll confirms repeated complete blocks before exposing them.
            add(new LfProtocolMatch("EM410x Electra", $"ID {hex}", hex, i, inverted));
        }
    }

    private static void MatchViking(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 24) != 0xF20000) continue;
            var id = new byte[4];
            byte crc = 0x5A;
            for (var b = 0; b < 4; b++)
            {
                id[b] = (byte)ReadBits64(bits, i + 24 + b * 8, 8);
                crc ^= id[b];
            }
            if (crc != (byte)ReadBits64(bits, i + 56, 8)) continue;
            var hex = Convert.ToHexString(id);
            add(new LfProtocolMatch("Viking", $"ID {hex}", hex, i, inverted));
        }
    }

    private static void MatchJablotron(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 16) != 0xFFFF || bits[i + 16] != 0) continue;
            var id = new byte[5];
            byte sum = 0;
            for (var b = 0; b < 5; b++)
            {
                id[b] = (byte)ReadBits64(bits, i + 16 + b * 8, 8);
                sum += id[b];
            }
            if ((byte)(sum ^ 0x3A) != (byte)ReadBits64(bits, i + 56, 8)) continue;
            var hex = Convert.ToHexString(id);
            add(new LfProtocolMatch("Jablotron", $"ID {hex}", hex, i, inverted));
        }
    }

    private static void MatchPac(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 128 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 19) != 0x7F902) continue;
            var payload = new byte[12];
            var ok = true;
            for (var f = 0; f < 12; f++)
            {
                var s = i + 8 + f * 10;
                if (bits[s] != 0 || bits[s + 9] != 1) { ok = false; break; }
                byte val = 0;
                var ones = bits[s + 8];
                for (var b = 0; b < 7; b++)
                {
                    var bit = bits[s + 1 + b];
                    val |= (byte)(bit << b);
                    ones += bit;
                }
                if ((ones & 1) == 0) { ok = false; break; }
                payload[f] = val;
            }
            if (!ok || payload[0] != 0x02) continue;
            byte xor = 0;
            for (var k = 3; k < 11; k++) xor ^= payload[k];
            if (xor != payload[11]) continue;
            var idBytes = payload.AsSpan(3, 8);
            var text = Encoding.ASCII.GetString(idBytes);
            add(new LfProtocolMatch("PAC / Stanley", $"ID \"{text}\"", Convert.ToHexString(idBytes), i, inverted));
        }
    }

    private static void MatchHidProx(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        // SOF 0x1D (8 bits) + 44 Manchester bit-pairs (88 FSK bits) = 96 FSK bits.
        for (var i = 0; i + 96 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 8) != 0x1D) continue;
            ulong raw = 0;
            var valid = true;
            for (var b = 0; b < 44; b++)
            {
                var h0 = bits[i + 8 + b * 2];
                var h1 = bits[i + 8 + b * 2 + 1];
                if (h0 == h1) { valid = false; break; }
                raw = (raw << 1) | (h0 == 1 && h1 == 0 ? 1UL : 0UL);
            }
            if (!valid || raw == 0) continue;

            var summary = FormatHidWiegand(raw);
            if (summary is null) continue;
            add(new LfProtocolMatch("HID Prox", summary, raw.ToString("X11"), i, inverted));
        }
    }

    private static string? FormatHidWiegand(ulong raw)
    {
        // Determine bit length matching hidprox.c::hidprox_codec_get_length
        int len;
        if ((raw >> 37) == 0 && (raw & (1UL << 36)) != 0) len = 37;
        else
        {
            var top = (uint)((raw >> 26) & 0x7FF);
            len = 25;
            while (top != 0) { top >>= 1; len++; }
        }
        if (len == 26)
        {
            var evenOk = Parity32((uint)((raw >> 13) & 0xFFF)) == ((raw >> 25) & 1);
            var oddOk = (Parity32((uint)((raw >> 1) & 0xFFF)) ^ 1) == (raw & 1);
            if (!evenOk || !oddOk) return null;
            var fc = (uint)((raw >> 17) & 0xFF);
            var cn = (uint)((raw >> 1) & 0xFFFF);
            return $"H10301 (26-bit) FC={fc}, CN={cn}";
        }
        if (len is < 26 or > 44) return null;
        return $"Wiegand {len}-bit (raw 0x{raw:X})";
    }

    private static uint Parity32(uint v) => (uint)(System.Numerics.BitOperations.PopCount(v) & 1);

    private static void MatchIoProx(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 10) != 0x001) continue; // 9 zeros + 1
            if (bits[i + 17] != 1 || bits[i + 26] != 1 || bits[i + 35] != 1 || bits[i + 44] != 1 ||
                bits[i + 53] != 1 || bits[i + 62] != 1 || bits[i + 63] != 1) continue;
            var b1 = (byte)ReadBits64(bits, i + 9, 8);
            if (b1 != 0xF0) continue;
            var b2 = (byte)ReadBits64(bits, i + 18, 8);
            var b3 = (byte)ReadBits64(bits, i + 27, 8);
            var b4 = (byte)ReadBits64(bits, i + 36, 8);
            var b5 = (byte)ReadBits64(bits, i + 45, 8);
            var b6 = (byte)ReadBits64(bits, i + 54, 8);
            var sum = (byte)(b1 + b2 + b3 + b4 + b5);
            if ((byte)(0xFF - sum) != b6) continue;
            var cn = (ushort)((b4 << 8) | b5);
            var raw8 = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(raw8, ReadBits64(bits, i, 64));
            add(new LfProtocolMatch("ioProx", $"Ver={b3}, FC={b2}, CN={cn}", Convert.ToHexString(raw8), i, inverted));
        }
    }

    private static void MatchPyramid(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 128 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 24) != 0x000101) continue;
            var frame = new byte[16];
            var ok = true;
            for (var g = 0; g < 16; g++)
            {
                var val = (byte)ReadBits64(bits, i + g * 8, 8);
                frame[g] = val;
                if (g is >= 1 and <= 14 && (System.Numerics.BitOperations.PopCount(val) & 1) == 0)
                {
                    ok = false;
                    break;
                }
            }
            if (!ok) continue;
            byte crc = 0;
            for (var k = 2; k <= 14; k++)
            {
                crc ^= frame[k];
                for (var b = 0; b < 8; b++) crc = (crc & 1) != 0 ? (byte)((crc >> 1) ^ 0x8C) : (byte)(crc >> 1);
            }
            if (crc != frame[15]) continue;
            var (fmt, fc, cn) = PyramidFrame.Decode(frame);
            var summary = fc is { } fac ? $"{fmt}-bit FC={fac}, CN={cn}" : $"{fmt}-bit CN={cn}";
            add(new LfProtocolMatch("Pyramid", summary, Convert.ToHexString(frame), i, inverted));
        }
    }

    private static void MatchParadox(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 96 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 8) != 0x0F) continue;
            var frame = new byte[ParadoxFrame.Length];
            for (var j = 0; j < frame.Length; j++) frame[j] = (byte)ReadBits64(bits, i + j * 8, 8);
            if (ParadoxFrame.TryDecode(frame, out var facility, out var card))
                add(new LfProtocolMatch("Paradox", $"FC={facility}, CN={card}", Convert.ToHexString(frame), i, inverted));
        }
    }

    private static void MatchIdteck(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 32) != 0x4944544B) continue; // "IDTK"
            var raw = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(raw, ReadBits64(bits, i, 64));
            var hex = Convert.ToHexString(raw);
            add(new LfProtocolMatch("IDTECK", $"ID {hex}", hex, i, inverted));
        }
    }

    private static void MatchIndala64(byte[] bits, bool inverted, Action<LfProtocolMatch> add)
    {
        for (var i = 0; i + 64 <= bits.Length; i++)
        {
            if (ReadBits64(bits, i, 32) != 0xA0000000) continue;
            var w = ReadBits64(bits, i, 64);
            var raw = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(raw, w);
            var hex = Convert.ToHexString(raw);
            add(new LfProtocolMatch("Indala 64", $"ID {hex}", hex, i, inverted));
        }
    }
}
