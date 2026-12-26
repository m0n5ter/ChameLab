using System;
using System.Collections.Generic;
using System.Linq;

namespace ChameLab.Models;

using Protocol;
using ChameLab.Localization;

public enum DeviceModel { Ultra = 0, Lite = 1 }

public sealed record DeviceInfo
{
    public required string FirmwareVersion { get; init; }
    public required string GitVersion { get; init; }
    public required DeviceModel Model { get; init; }
    public required string ChipId { get; init; }
    public required string Address { get; init; }
    public DeviceMode Mode { get; init; }

    /// <summary>The firmware takes per-card slot LED colors (ChameLab firmware, not the original one).</summary>
    public bool SupportsSlotColors { get; init; }

    /// <summary>The firmware supports dynamic per-card LED color mode (1908/1909) and color in profile metadata.</summary>
    public bool SupportsSlotColorModes { get; init; }

    /// <summary>True when the firmware pauses HF card cycling while nonce collection or password detection is enabled (v2.5.56-cl.dev.1 / v2.5.57-cl+).</summary>
    public bool SupportsDetectionCyclingPause
    {
        get
        {
            if (global::ChameLab.Protocol.FirmwareVersion.OfDevice(GitVersion, FirmwareVersion) is not { } version)
                return false;
            if (version.CompareTo(new FirmwareVersion(2, 5, 57, 0)) >= 0) return true;
            return version is { Major: 2, Minor: 5, Patch: 56 }
                && (version.Commits > 0 || version.Label?.Contains(".dev.", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    /// <summary>The full firmware version for display (<c>v2.3.2-cl</c>), not just <c>major.minor</c>.</summary>
    public string FullFirmwareVersion => global::ChameLab.Protocol.FirmwareVersion.Describe(GitVersion, FirmwareVersion);

    public string ModelName => Model == DeviceModel.Lite ? "Chameleon Lite" : "Chameleon Ultra";
}

public sealed record BatteryInfo(int Millivolts, int Percent, BatteryCondition? Condition = null)
{
    public double Volts => Millivolts / 1000.0;

    /// <summary>Short condition label, or null when the firmware does not report it (before v2.3.0).</summary>
    public string? ConditionText => Condition switch
    {
        BatteryCondition.Critical => Strings.Battery_Critical,
        BatteryCondition.Low => Strings.Battery_Low,
        BatteryCondition.Fair => Strings.Battery_Fair,
        BatteryCondition.Good => Strings.Battery_Good,
        BatteryCondition.Excellent => Strings.Battery_Excellent,
        _ => null,
    };
}

/// <summary>Battery condition hint the firmware derives from the remaining capacity.</summary>
public enum BatteryCondition : byte
{
    Critical = 0,
    Low = 1,
    Fair = 2,
    Good = 3,
    Excellent = 4,
}

/// <summary>Firmware-level slot LED color source (commands 1908/1909).</summary>
public enum DeviceSlotColorMode : byte
{
    Default = 0,
    Card = 1,
    Custom = 2,
}

/// <summary>Per-slot summary used to render the slot grid.</summary>
public sealed class SlotInfo
{
    public required int Index { get; init; }          // 1..8
    public TagSpecificType HfType { get; set; } = TagSpecificType.Undefined;
    public TagSpecificType LfType { get; set; } = TagSpecificType.Undefined;
    public bool HfEnabled { get; set; }
    public bool LfEnabled { get; set; }
    public string HfNick { get; set; } = string.Empty;
    public string LfNick { get; set; } = string.Empty;
    /// <summary>LED color of the HF / LF card as #RRGGBB, null = the firmware's default HF/LF color.</summary>
    public string? HfColor { get; set; }
    public string? LfColor { get; set; }
    /// <summary>Firmware LED color mode for HF / LF, null on older firmware without 1909.</summary>
    public DeviceSlotColorMode? HfColorMode { get; set; }
    public DeviceSlotColorMode? LfColorMode { get; set; }
    /// <summary>The LF cards the LF card cycles through after its own (filled by ReadLfCyclesAsync).</summary>
    public LfCardCycle? LfCycle { get; set; }
    public int LfFrequencyHz { get; set; } = LfFrequencies.DefaultHz;
    public LfCycleCard[] LfCycleCards => LfCycle?.Extras ?? [];
    public int? LfCyclePosition { get; set; }
    public int HfProfileCount { get; set; }
    public int HfProfileSelectedIndex { get; set; }
    public HfProfileHeader[] HfProfileHeaders { get; set; } = [];
    public int LfProfileCount { get; set; }
    public int LfProfileSelectedIndex { get; set; }
    public LfProfileSummary[] LfProfileSummaries { get; set; } = [];
    public bool IsActive { get; set; }
}

/// <summary>MIFARE Classic emulator settings of a slot; null where the firmware can't tell.</summary>
public sealed record Mf1EmulatorSettings(
    bool Gen1a, bool Gen2, bool BlockAntiColl, bool Detection, EmulatorWriteMode WriteMode,
    MifareClassicPrngType? Prng, bool? FieldOffReset, uint? StaticNonce = null);

/// <summary>A null nonce indicates legacy firmware with the fixed 01020304 value.</summary>
public sealed record Mf1PrngConfig(MifareClassicPrngType Type, uint? StaticNonce)
{
    public const uint DefaultStaticNonce = 0x01020304;
}

/// <summary>Ultralight / NTAG emulator settings of a slot; null where the firmware can't tell.</summary>
public sealed record Mf0EmulatorSettings(bool UidMagic, EmulatorWriteMode WriteMode, bool? Detection);

/// <summary>The emulator settings of a slot's HF card (at most one is set, matching its type).</summary>
public sealed record SlotEmulatorSettings(Mf1EmulatorSettings? Mf1, Mf0EmulatorSettings? Mf0)
{
    public static readonly SlotEmulatorSettings None = new(null, null);
}

/// <summary>One frequency of a slot, read back so it can be put into another slot.</summary>
public sealed record SlotSide(CardSave Card, string Nick, string? Color, bool Enabled, DeviceSlotColorMode? ColorMode = null);

/// <summary>Everything a slot holds: its HF and LF cards (null when empty) and the HF emulator settings.</summary>
public sealed record SlotContent(int Index, SlotSide? Hf, SlotSide? Lf, SlotEmulatorSettings Emulator, LfCardCycle? LfCycle = null,
    HfCardList? HfProfiles = null, LfCardList? LfProfiles = null)
{
    public IEnumerable<CardSave> Cards => new[] { Hf?.Card, Lf?.Card }.OfType<CardSave>();
}

/// <summary>Result of an ISO14443-A scan.</summary>
public sealed record Hf14aTag(byte[] Uid, byte[] Atqa, byte Sak, byte[] Ats)
{
    public string UidHex => Convert.ToHexString(Uid);
    public string AtqaHex => Convert.ToHexString(Atqa);
    public string SakHex => Sak.ToString("X2");
    public string AtsHex => Ats.Length == 0 ? "-" : Convert.ToHexString(Ats);
}

public sealed record Em410xTag(TagSpecificType Type, byte[] Id)
{
    public string IdHex => Convert.ToHexString(Id);
}

/// <summary>One captured MIFARE Classic auth nonce record (for mfkey32 recovery).</summary>
public sealed record DetectionLog(
    int Block, MfKeyType KeyType, bool IsNested, byte[] Uid, byte[] Nt, byte[] Nr, byte[] Ar)
{
    public string UidHex => Convert.ToHexString(Uid);
    public string NtHex => Convert.ToHexString(Nt);
    public string NrHex => Convert.ToHexString(Nr);
    public string ArHex => Convert.ToHexString(Ar);
    public char KeyChar => KeyType == MfKeyType.A ? 'A' : 'B';
}

/// <summary>PRNG distance between the known-key nonce and the target (device <c>Mf1DetectNtDist</c>), used by the nested attack.</summary>
public sealed record NtDistance(uint Uid, uint Distance);

/// <summary>One nested-attack nonce sample: the tag nonce, its encrypted form and (weak PRNG only) three low parity bits.</summary>
public sealed record NestedNonce(uint Nt, uint NtEnc, byte Parity);

/// <summary>One darkside round captured from the card (device <c>Mf1DarksideAcquire</c>), fed to <see cref="Services.DarksideRecovery"/>.</summary>
public sealed record DarksideItem(uint Nt, ulong Ks1, ulong Par, uint Nr, uint Ar);

/// <summary>Result of a single darkside acquisition round: firmware status and captured data when <see cref="DarksideResult.Vulnerable"/>.</summary>
public sealed record DarksideCapture(DarksideResult Status, uint Uid = 0, DarksideItem? Item = null);

/// <summary>How a darkside acquisition ended; only <see cref="Vulnerable"/> yields usable data.</summary>
public enum DarksideResult
{
    Vulnerable = 0,
    CantFixNt = 1,
    LuckAuthOk = 2,
    NotSendingNack = 3,
    TagChanged = 4,
    Fixed = 5,
}

/// <summary>Result of a non-EM LF scan: the raw emulator ID (decoded by <see cref="LfIdDecoder"/>).</summary>
public sealed record LfScanResult(TagSpecificType Type, byte[] Id)
{
    public string IdHex => Convert.ToHexString(Id);
}

/// <summary>
/// An Ultralight / NTAG card read from the reader. Unread pages are empty in
/// <see cref="CardSave.Data"/>; from <see cref="LockedFrom"/> on the card refused to answer
/// (password-protected, or the Ultralight C key pages). <see cref="KeyAccepted"/> is null when
/// no key was given or, with <see cref="KeyNotNeeded"/>, when the card's configuration showed
/// that nothing needs the password, so it was not presented; <see cref="Pack"/> is what the
/// card answered to an accepted PWD. With <see cref="CardLost"/> the card stopped answering at
/// <see cref="LockedFrom"/> rather than refusing the page. <see cref="Pwd"/> is the PWD the card
/// accepted; with <see cref="KnownKeyUsed"/> it was the card's remembered password, as none was given.
/// </summary>
public sealed record UltralightDumpResult(
    CardSave Card, int PagesRead, int PageCount, int? LockedFrom, bool? KeyAccepted, byte[]? Pack,
    bool KeyNotNeeded = false, bool CardLost = false, byte[]? Pwd = null, bool KnownKeyUsed = false);
