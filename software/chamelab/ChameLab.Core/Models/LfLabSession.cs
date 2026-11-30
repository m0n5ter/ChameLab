using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChameLab.Localization;

namespace ChameLab.Models;

/// <summary>Portable analysis session; raw .bin import/export remains available.</summary>
public sealed record LfLabSession
{
    public const int MaxSamples = 1_048_576;
    public int Version { get; init; } = 1;
    public int SamplePeriodUs { get; init; } = LfSniff.SampleUs;
    public byte[] Samples { get; init; } = [];
    public string? Source { get; init; }
    public DateTimeOffset SavedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public LfFilterOptions Filters { get; init; } = new();
    public LfDemodulatorKind Demodulator { get; init; }
    public int ClockDivisor { get; init; } = 64;
    public int? Phase { get; init; }
    public bool Invert { get; init; }
    public int SelectionStart { get; init; } = -1;
    public int SelectionEnd { get; init; } = -1;
    public bool AnalyzeSelection { get; init; }
    public int RepeatBits { get; init; } = 64;
    public bool RecoverRepeats { get; init; }
    public string Bits { get; init; } = "";
    public LfSavedMatch[] Matches { get; init; } = [];

    public byte[] Encode() => JsonSerializer.SerializeToUtf8Bytes(this, LfLabJsonContext.Default.LfLabSession);

    public static LfLabSession Decode(ReadOnlySpan<byte> data)
    {
        var session = JsonSerializer.Deserialize(data, LfLabJsonContext.Default.LfLabSession);
        if (session is null || session.Version != 1 || session.SamplePeriodUs != LfSniff.SampleUs ||
            session.Samples is not { Length: > 0 and <= MaxSamples } || session.Filters is not { } filters ||
            !Enum.IsDefined(session.Demodulator) || session.ClockDivisor is < 4 or > 256 ||
            session.RepeatBits is < 32 or > 256 ||
            session.Phase is < 0 || session.Phase >= session.ClockDivisor ||
            filters.MedianWindow is < 1 or > 21 || filters.MedianWindow % 2 == 0 ||
            filters.SettleSamples is < 0 or > 8192 || filters.HysteresisPercent is < 0 or > 95 ||
            filters.MinPulseSamples is < 0 or > 256 || filters.ThresholdOverride is < 0 or > 255 ||
            (session.SelectionStart != -1 && (session.SelectionStart < 0 || session.SelectionEnd <= session.SelectionStart ||
                session.SelectionEnd > session.Samples.Length)) ||
            (session.SelectionStart == -1 && (session.SelectionEnd != -1 || session.AnalyzeSelection)))
            throw new FormatException(Strings.Tools_LabInvalidCapture);
        return session;
    }
}

public sealed record LfSavedMatch(string Protocol, string Hex, LfMatchConfidence Confidence, int Repeats, int Start, int End);

[JsonSerializable(typeof(LfLabSession))]
internal partial class LfLabJsonContext : JsonSerializerContext;
