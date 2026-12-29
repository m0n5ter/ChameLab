using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ChameLab.Localization;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>Device-level settings stored on the Chameleon itself.</summary>
public sealed record DeviceSettingsBackup(
    AnimationMode AnimationMode,
    int SleepTimeout,
    ButtonPressFunction ButtonAShort,
    ButtonPressFunction ButtonBShort,
    ButtonPressFunction ButtonALong,
    ButtonPressFunction ButtonBLong,
    int? LongPressThreshold = null,
    bool? BlePairingEnabled = null,
    string? BlePin = null,
    bool? ButtonWakeLock = null,
    int? LedBrightness = null);

/// <summary>
/// Full snapshot of a Chameleon device's data: device settings, operating mode,
/// active slot, and all eight emulation slots (cards, nicks, LED colors,
/// emulator settings, and LF card cycles).
/// </summary>
public sealed record DeviceBackup(
    DateTimeOffset ExportedAt,
    string ChipId,
    DeviceModel Model,
    string FirmwareVersion,
    int ActiveSlot,
    DeviceMode Mode,
    DeviceSettingsBackup Settings,
    IReadOnlyList<SlotContent> Slots)
{
    public const string FormatTag = "chamelab-device-backup";
    public const int CurrentVersion = 2;
    public const int SlotCount = 8;

    public byte[] ToBytes() => Encoding.UTF8.GetBytes(ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

    public JsonObject ToJson()
    {
        var settings = new JsonObject
        {
            ["animationMode"] = (int)Settings.AnimationMode,
            ["sleepTimeout"] = Settings.SleepTimeout,
            ["buttonAShort"] = (int)Settings.ButtonAShort,
            ["buttonBShort"] = (int)Settings.ButtonBShort,
            ["buttonALong"] = (int)Settings.ButtonALong,
            ["buttonBLong"] = (int)Settings.ButtonBLong,
        };
        if (Settings.LongPressThreshold is { } threshold)
            settings["longPressThreshold"] = threshold;
        if (Settings.ButtonWakeLock is { } wakeLock)
            settings["buttonWakeLock"] = wakeLock;
        if (Settings.LedBrightness is { } ledBrightness)
            settings["ledBrightness"] = Math.Clamp(ledBrightness, 0, 100);
        if (Settings.BlePairingEnabled is { } blePairing)
            settings["blePairingEnabled"] = blePairing;
        if (!string.IsNullOrEmpty(Settings.BlePin))
            settings["blePin"] = Settings.BlePin;

        var slots = new JsonArray();
        foreach (var slot in Slots.OrderBy(s => s.Index))
            slots.Add((JsonNode)SlotToJson(slot));

        return new JsonObject
        {
            ["format"] = FormatTag,
            ["version"] = CurrentVersion,
            ["exportedAt"] = ExportedAt.ToString("O"),
            ["chipId"] = ChipId,
            ["model"] = (int)Model,
            ["firmware"] = FirmwareVersion,
            ["activeSlot"] = Math.Clamp(ActiveSlot, 1, SlotCount),
            ["mode"] = (int)Mode,
            ["settings"] = settings,
            ["slots"] = slots,
        };
    }

    public static DeviceBackup FromBytes(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data).TrimStart('\uFEFF');
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException ex) { throw new FormatException(Strings.DeviceBackup_Invalid, ex); }
        return FromJson(node ?? throw new FormatException(Strings.DeviceBackup_Invalid));
    }

    public static DeviceBackup FromJson(JsonNode node)
    {
        if (node is not JsonObject o || (string?)o["format"] != FormatTag)
            throw new FormatException(Strings.DeviceBackup_Invalid);

        var version = (int?)o["version"] ?? 0;
        if (version < 1 || version > CurrentVersion)
            throw new FormatException(string.Format(Strings.DeviceBackup_UnsupportedVersion, version));

        var exportedAt = DateTimeOffset.TryParse((string?)o["exportedAt"], out var ts)
            ? ts
            : DateTimeOffset.UtcNow;

        var chipId = (string?)o["chipId"] ?? string.Empty;
        var model = ParseEnum(o["model"], DeviceModel.Ultra);
        var firmware = (string?)o["firmware"] ?? string.Empty;
        var activeSlot = Math.Clamp((int?)o["activeSlot"] ?? 1, 1, SlotCount);
        var mode = ParseEnum(o["mode"], DeviceMode.Tag);

        if (o["settings"] is not JsonObject so)
            throw new FormatException(Strings.DeviceBackup_Invalid);

        var blePin = (string?)so["blePin"];
        if (blePin is not null && !(blePin.Length == 6 && blePin.All(char.IsAsciiDigit)))
            blePin = null;

        var settings = new DeviceSettingsBackup(
            AnimationMode: ParseEnum(so["animationMode"], AnimationMode.Full),
            SleepTimeout: Math.Clamp((int?)so["sleepTimeout"] ?? 8, 5, 60),
            ButtonAShort: ParseEnum(so["buttonAShort"], ButtonPressFunction.NextSlot),
            ButtonBShort: ParseEnum(so["buttonBShort"], ButtonPressFunction.PrevSlot),
            ButtonALong: ParseEnum(so["buttonALong"], ButtonPressFunction.None),
            ButtonBLong: ParseEnum(so["buttonBLong"], ButtonPressFunction.None),
            LongPressThreshold: so["longPressThreshold"] is { } lpt ? Math.Clamp((int)lpt, 100, 2000) : null,
            BlePairingEnabled: (bool?)so["blePairingEnabled"],
            BlePin: blePin,
            ButtonWakeLock: (bool?)so["buttonWakeLock"],
            LedBrightness: so["ledBrightness"] is { } lb ? Math.Clamp((int)lb, 0, 100) : null);

        if (o["slots"] is not JsonArray sa)
            throw new FormatException(Strings.DeviceBackup_Invalid);

        var byIndex = new Dictionary<int, SlotContent>();
        foreach (var item in sa)
        {
            if (item is not JsonObject slotObj) throw new FormatException(Strings.DeviceBackup_Invalid);
            var slot = SlotFromJson(slotObj);
            byIndex[slot.Index] = slot;
        }

        var slots = new List<SlotContent>(SlotCount);
        for (var i = 1; i <= SlotCount; i++)
            slots.Add(byIndex.TryGetValue(i, out var existing)
                ? existing
                : new SlotContent(i, null, null, SlotEmulatorSettings.None, null));

        return new DeviceBackup(exportedAt, chipId, model, firmware, activeSlot, mode, settings, slots);
    }

    private static JsonObject SlotToJson(SlotContent slot)
    {
        var o = new JsonObject
        {
            ["index"] = slot.Index,
        };
        if (slot.Hf is not null) o["hf"] = SideToJson(slot.Hf);
        if (slot.Lf is not null) o["lf"] = SideToJson(slot.Lf);
        if (slot.Emulator != SlotEmulatorSettings.None) o["emulator"] = EmulatorToJson(slot.Emulator);
        if (slot.LfCycle is not null) o["lfCycle"] = LfCycleToJson(slot.LfCycle);
        if (slot.HfProfiles is { } hfProfiles)
        {
            var cards = new JsonArray();
            foreach (var profile in hfProfiles.Cards) cards.Add((JsonNode?)JsonValue.Create(Convert.ToBase64String(HfCompactCodec.Encode(profile.Card))));
            var hpObj = new JsonObject { ["selected"] = hfProfiles.SelectedIndex, ["cards"] = cards };
            if (hfProfiles.Emulator is { } shared && shared != slot.Emulator)
                hpObj["emulator"] = EmulatorToJson(shared);
            else if (hfProfiles.Emulator is not null)
                hpObj["sharedEmulator"] = true;
            if (hfProfiles.Switch is { } hsw)
            {
                hpObj["mode"] = (int)hsw.Mode;
                hpObj["timingPrimary"] = hsw.TimingPrimary;
                hpObj["silenceSteps"] = hsw.SilenceSteps;
            }
            if (hfProfiles.Cards.Any(c => c.Meta is { IsEmpty: false }))
                hpObj["metadata"] = MetadataToJson(hfProfiles.Cards.Select(c => c.Meta ?? ProfileMetadata.Empty));
            o["hfProfiles"] = hpObj;
        }
        if (slot.LfProfiles is { } lfProfiles)
        {
            var cards = new JsonArray();
            foreach (var profile in lfProfiles.Cards)
                cards.Add((JsonNode)new JsonObject { ["type"] = (int)profile.Type, ["id"] = Convert.ToHexString(profile.Id), ["frequencyHz"] = profile.EffectiveFrequencyHz });
            var lpObj = new JsonObject { ["selected"] = lfProfiles.SelectedIndex, ["cards"] = cards };
            if (lfProfiles.Switch is { } lsw)
            {
                lpObj["mode"] = (int)lsw.Mode;
                lpObj["timingPrimary"] = lsw.TimingPrimary;
                lpObj["silenceSteps"] = lsw.SilenceSteps;
            }
            if (lfProfiles.Metadata is { Length: > 0 } lmeta && lmeta.Any(m => !m.IsEmpty))
                lpObj["metadata"] = MetadataToJson(lmeta);
            o["lfProfiles"] = lpObj;
        }
        return o;
    }

    private static SlotContent SlotFromJson(JsonObject o)
    {
        var index = (int?)o["index"] ?? 0;
        if (index is < 1 or > SlotCount)
            throw new FormatException(Strings.DeviceBackup_Invalid);

        var hf = o["hf"] is JsonObject hfObj ? SideFromJson(hfObj) : null;
        var lf = o["lf"] is JsonObject lfObj ? SideFromJson(lfObj) : null;
        var emulator = o["emulator"] is JsonObject emuObj ? EmulatorFromJson(emuObj) : SlotEmulatorSettings.None;
        var lfCycle = o["lfCycle"] is JsonObject cycObj ? LfCycleFromJson(cycObj) : null;
        HfCardList? hfProfiles = null;
        if (o["hfProfiles"] is JsonObject hp)
        {
            var cards = hp["cards"] as JsonArray ?? throw new FormatException(Strings.DeviceBackup_Invalid);
            var selected = (int?)hp["selected"] ?? 0;
            StoredCardLists.ValidateSelection(cards.Count, selected);
            var metaArr = MetadataFromJson(hp["metadata"] as JsonArray, cards.Count);
            var profiles = cards.Select((node, idx) =>
            {
                var encoded = (string?)node ?? throw new FormatException(Strings.DeviceBackup_Invalid);
                if (encoded.Length > (HfCompactCodec.MaxRecordBytes + 2) / 3 * 4) throw new FormatException(Strings.DeviceBackup_Invalid);
                return new StoredHfCard(0, HfCompactCodec.Decode(Convert.FromBase64String(encoded)), metaArr?[idx]);
            }).ToArray();
            CardSwitchSettings? hsw = hp["mode"] is not null
                ? new CardSwitchSettings(
                    ParseEnum(hp["mode"], CardSwitchMode.PerField),
                    (int?)hp["timingPrimary"] ?? CardSwitchSettings.HfDwellDefault,
                    (int?)hp["silenceSteps"] ?? CardSwitchSettings.HfSilenceDefault).Normalize(true)
                : null;
            hfProfiles = new HfCardList(profiles, selected, Switch: hsw)
                { Emulator = hp["emulator"] is JsonObject settings ? EmulatorFromJson(settings)
                    : (bool?)hp["sharedEmulator"] == true ? emulator : null };
        }
        LfCardList? lfProfiles = null;
        if (o["lfProfiles"] is JsonObject lp)
        {
            var cards = lp["cards"] as JsonArray ?? throw new FormatException(Strings.DeviceBackup_Invalid);
            var selected = (int?)lp["selected"] ?? 0;
            StoredCardLists.ValidateSelection(cards.Count, selected);
            var profiles = cards.Select(node =>
            {
                var card = node as JsonObject ?? throw new FormatException(Strings.DeviceBackup_Invalid);
                var profile = new LfCycleCard((TagSpecificType)((int?)card["type"] ?? 0),
                    Convert.FromHexString((string?)card["id"] ?? ""), (int?)card["frequencyHz"] ?? LfFrequencies.DefaultHz);
                if (!profile.IsValid) throw new FormatException(Strings.DeviceBackup_Invalid);
                return profile;
            }).ToArray();
            var lmetaArr = MetadataFromJson(lp["metadata"] as JsonArray, cards.Count);
            CardSwitchSettings? lsw = lp["mode"] is not null
                ? new CardSwitchSettings(
                    ParseEnum(lp["mode"], CardSwitchMode.PerField),
                    (int?)lp["timingPrimary"] ?? CardSwitchSettings.LfBurstsDefault,
                    (int?)lp["silenceSteps"] ?? CardSwitchSettings.LfSilenceDefault).Normalize(false)
                : null;
            lfProfiles = new LfCardList(profiles, selected, Switch: lsw, Metadata: lmetaArr);
        }
        return new SlotContent(index, hf, lf, emulator, lfCycle, hfProfiles, lfProfiles);
    }

    private static JsonArray MetadataToJson(IEnumerable<ProfileMetadata> entries)
    {
        var arr = new JsonArray();
        foreach (var entry in entries)
        {
            var item = new JsonObject();
            if (entry.CardId is { } guid && guid != Guid.Empty) item["id"] = guid.ToString();
            if (!string.IsNullOrEmpty(entry.Name)) item["name"] = entry.Name;
            if (ProfileMetadata.NormalizeColor(entry.Color) is { } color) item["color"] = color;
            arr.Add((JsonNode)item);
        }
        return arr;
    }

    private static ProfileMetadata[]? MetadataFromJson(JsonArray? arr, int count)
    {
        if (arr is null) return null;
        var result = new ProfileMetadata[count];
        for (var i = 0; i < count; i++)
        {
            if (i < arr.Count && arr[i] is JsonObject mo)
            {
                var rawId = (string?)mo["id"];
                var id = Guid.TryParse(rawId, out var parsed) && parsed != Guid.Empty ? parsed : Guid.NewGuid();
                var name = ProfileMetadata.ClampName((string?)mo["name"]);
                var color = ProfileMetadata.NormalizeColor((string?)mo["color"]);
                result[i] = new ProfileMetadata(id, name, color);
            }
            else
            {
                result[i] = ProfileMetadata.EnsureGuid(null);
            }
        }
        return result;
    }

    private static JsonObject SideToJson(SlotSide side)
    {
        var o = new JsonObject
        {
            ["card"] = side.Card.ToJson(),
            ["nick"] = side.Nick,
            ["enabled"] = side.Enabled,
        };
        if (side.Color is not null) o["color"] = side.Color;
        if (side.ColorMode is { } mode) o["colorMode"] = (int)mode;
        return o;
    }

    private static SlotSide SideFromJson(JsonObject o)
    {
        if (o["card"] is not JsonObject cardObj)
            throw new FormatException(Strings.DeviceBackup_Invalid);
        var card = CardSave.FromJson(cardObj);
        var nick = (string?)o["nick"] ?? string.Empty;
        var color = o["color"] is JsonValue ? CardSave.NormalizeColor((string?)o["color"]) : null;
        var enabled = (bool?)o["enabled"] ?? true;
        DeviceSlotColorMode? colorMode = o["colorMode"] is JsonValue
            ? ParseEnum(o["colorMode"], DeviceSlotColorMode.Default)
            : null;
        return new SlotSide(card, nick, color, enabled, colorMode);
    }

    public static JsonObject EmulatorToJson(SlotEmulatorSettings emu)
    {
        var o = new JsonObject();
        if (emu.Mf1 is { } m)
        {
            var mf1 = new JsonObject
            {
                ["gen1a"] = m.Gen1a,
                ["gen2"] = m.Gen2,
                ["blockAntiColl"] = m.BlockAntiColl,
                ["detection"] = m.Detection,
                ["writeMode"] = (int)m.WriteMode,
            };
            if (m.Prng is { } prng) mf1["prng"] = (int)prng;
            if (m.FieldOffReset is { } fieldOff) mf1["fieldOffReset"] = fieldOff;
            if (m.StaticNonce is { } nonce) mf1["staticNonce"] = nonce;
            o["mf1"] = mf1;
        }
        if (emu.Mf0 is { } u)
        {
            var mf0 = new JsonObject
            {
                ["uidMagic"] = u.UidMagic,
                ["writeMode"] = (int)u.WriteMode,
            };
            if (u.Detection is { } det) mf0["detection"] = det;
            o["mf0"] = mf0;
        }
        return o;
    }

    public static SlotEmulatorSettings EmulatorFromJson(JsonObject o)
    {
        Mf1EmulatorSettings? mf1 = null;
        if (o["mf1"] is JsonObject m)
        {
            mf1 = new Mf1EmulatorSettings(
                Gen1a: (bool?)m["gen1a"] ?? false,
                Gen2: (bool?)m["gen2"] ?? false,
                BlockAntiColl: (bool?)m["blockAntiColl"] ?? false,
                Detection: (bool?)m["detection"] ?? false,
                WriteMode: ParseEnum(m["writeMode"], EmulatorWriteMode.Normal),
                Prng: m["prng"] is not null ? ParseEnum(m["prng"], MifareClassicPrngType.Weak) : null,
                FieldOffReset: (bool?)m["fieldOffReset"],
                StaticNonce: m["staticNonce"] is { } sn ? (uint)sn : null);
        }

        Mf0EmulatorSettings? mf0 = null;
        if (o["mf0"] is JsonObject u)
        {
            mf0 = new Mf0EmulatorSettings(
                UidMagic: (bool?)u["uidMagic"] ?? false,
                WriteMode: ParseEnum(u["writeMode"], EmulatorWriteMode.Normal),
                Detection: (bool?)u["detection"]);
        }

        return mf1 is null && mf0 is null ? SlotEmulatorSettings.None : new SlotEmulatorSettings(mf1, mf0);
    }

    private static JsonObject LfCycleToJson(LfCardCycle cycle)
    {
        var extras = new JsonArray();
        foreach (var card in cycle.Extras)
        {
            extras.Add((JsonNode)new JsonObject
            {
                ["type"] = (int)card.Type,
                ["id"] = Hex.Compact(card.Id),
                ["frequencyHz"] = card.EffectiveFrequencyHz,
            });
        }
        return new JsonObject
        {
            ["mode"] = (int)cycle.Mode,
            ["bursts"] = cycle.Bursts,
            ["gapSteps"] = cycle.GapSteps,
            ["primaryFrequencyHz"] = cycle.EffectivePrimaryFrequencyHz,
            ["extras"] = extras,
        };
    }

    private static LfCardCycle LfCycleFromJson(JsonObject o)
    {
        var extras = new List<LfCycleCard>();
        if (o["extras"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject eo) throw new FormatException(Strings.DeviceBackup_Invalid);
                var type = ParseEnum(eo["type"], TagSpecificType.Undefined);
                var id = Hex.Parse((string?)eo["id"] ?? string.Empty);
                var freq = LfFrequencies.Normalize((int?)eo["frequencyHz"] ?? LfFrequencies.DefaultHz);
                var card = new LfCycleCard(type, id, freq);
                if (!card.IsValid) throw new FormatException(Strings.DeviceBackup_Invalid);
                extras.Add(card);
            }
        }
        if (extras.Count > LfCardCycle.MaxCards - 1)
            throw new FormatException(Strings.DeviceBackup_Invalid);

        return new LfCardCycle(extras.ToArray())
        {
            Mode = ParseEnum(o["mode"], LfCycleMode.PerField),
            Bursts = Math.Clamp((int?)o["bursts"] ?? 1, 1, LfCardCycle.MaxBursts),
            GapSteps = Math.Clamp((int?)o["gapSteps"] ?? 0, 0, LfCardCycle.MaxGapSteps),
            PrimaryFrequencyHz = LfFrequencies.Normalize((int?)o["primaryFrequencyHz"] ?? LfFrequencies.DefaultHz),
        };
    }

    private static TEnum ParseEnum<TEnum>(JsonNode? node, TEnum fallback) where TEnum : struct, Enum
    {
        if (node is not JsonValue v) return fallback;
        if (v.TryGetValue<int>(out var n) && Enum.TryParse<TEnum>(n.ToString(), out var fromInt) && Enum.IsDefined(fromInt))
            return fromInt;
        if (v.TryGetValue<string>(out var s) && Enum.TryParse<TEnum>(s, true, out var fromStr) && Enum.IsDefined(fromStr))
            return fromStr;
        return fallback;
    }
}
