using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ChameLab.Models;

/// <summary>One selectable LF carrier frequency preset (in Hz).</summary>
public sealed record LfFrequencyPreset(int FrequencyHz, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// LF carrier frequency constants, normalization and presets.
/// Standard LF cards work at 125 kHz; non-standard readers (e.g. 134.2 kHz ISO 11784/11785
/// or readers dividing a microcontroller crystal to 120 / 128 / 133.33 / 134.83 kHz)
/// require matching the emulation bit timing to the reader's carrier frequency.
/// </summary>
public static class LfFrequencies
{
    public const int DefaultHz = 125_000;
    public const int MinHz = 100_000;
    public const int MaxHz = 160_000;

    /// <summary>Popular LF reader carrier frequencies, with 125 kHz first as the default.</summary>
    public static IReadOnlyList<LfFrequencyPreset> Presets { get; } =
    [
        new(125_000, "125 kHz"),
        new(120_000, "120 kHz"),
        new(121_210, "121.21 kHz"),
        new(123_080, "123.08 kHz"),
        new(128_000, "128 kHz"),
        new(129_030, "129.03 kHz"),
        new(133_330, "133.33 kHz"),
        new(134_200, "134.2 kHz"),
        new(134_830, "134.83 kHz"),
    ];

    public static int Normalize(int? freqHz) => freqHz is null or 0 ? DefaultHz : freqHz.Value;

    public static bool IsValid(int freqHz) => freqHz is >= MinHz and <= MaxHz;

    public static bool IsDefault(int? freqHz) => Normalize(freqHz) == DefaultHz;

    public static LfFrequencyPreset? FindPreset(int freqHz) =>
        Presets.FirstOrDefault(p => p.FrequencyHz == Normalize(freqHz));

    public static string FormatKHz(int freqHz)
    {
        var khz = Normalize(freqHz) / 1000m;
        return $"{khz.ToString("0.###", CultureInfo.InvariantCulture)} kHz";
    }
}
