using ChameLab.Localization;

using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>Experimental PWM timing profile for EM410X emulation.</summary>
public enum LfEmulationProfile : byte
{
    Standard = 0,
    KHz120 = 1,
    KHz122 = 2,
    KHz124 = 3,
    KHz125 = 4,
    KHz126 = 5,
    KHz128 = 6,
    KHz130 = 7,
    KHz134_83 = 8,
}

public static class LfEmulationProfileExtensions
{
    /// <summary>
    /// Indicates that the protocol has a reviewed custom-timing implementation.
    /// Callers must also check firmware capabilities before applying a custom profile.
    /// </summary>
    public static bool HasVerifiedCustomLfTiming(this TagSpecificType tag) =>
        tag is TagSpecificType.Em410x or TagSpecificType.Em410x16
            or TagSpecificType.Em410x32 or TagSpecificType.Em410x64;

    public static bool IsValid(this LfEmulationProfile profile) =>
        profile is >= LfEmulationProfile.Standard and <= LfEmulationProfile.KHz134_83;

    public static bool IsCustom(this LfEmulationProfile profile) =>
        profile.IsValid() && profile != LfEmulationProfile.Standard;

    public static string Label(this LfEmulationProfile profile) => profile switch
    {
        LfEmulationProfile.Standard => Strings.Cards_LfProfileStandard,
        LfEmulationProfile.KHz120 => Strings.Cards_LfProfile120KHz,
        LfEmulationProfile.KHz122 => Strings.Cards_LfProfile122KHz,
        LfEmulationProfile.KHz124 => Strings.Cards_LfProfile124KHz,
        LfEmulationProfile.KHz125 => Strings.Cards_LfProfile125KHz,
        LfEmulationProfile.KHz126 => Strings.Cards_LfProfile126KHz,
        LfEmulationProfile.KHz128 => Strings.Cards_LfProfile128KHz,
        LfEmulationProfile.KHz130 => Strings.Cards_LfProfile130KHz,
        LfEmulationProfile.KHz134_83 => Strings.Cards_LfProfile134_83KHz,
        _ => Strings.Cards_LfProfileStandard,
    };
}
