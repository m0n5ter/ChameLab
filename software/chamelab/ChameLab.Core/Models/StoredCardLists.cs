using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ChameLab.Protocol;

namespace ChameLab.Models;

public enum CardSwitchMode : byte
{
    PerField = 0,
    WhilePresent = 1,
    Manual = 2,
}

public sealed record CardSwitchSettings(CardSwitchMode Mode, int TimingPrimary, int SilenceSteps)
{
    public const int HfDwellMin = 1;
    public const int HfDwellMax = 100;
    public const int HfDwellDefault = 10;
    public const int HfSilenceDefault = 3;
    public const int LfBurstsMin = 1;
    public const int LfBurstsMax = 10;
    public const int LfBurstsDefault = 1;
    public const int LfSilenceDefault = 0;
    public const int MaxSilenceSteps = 30;

    public static CardSwitchSettings DefaultHf => new(CardSwitchMode.PerField, HfDwellDefault, HfSilenceDefault);
    public static CardSwitchSettings DefaultLf => new(CardSwitchMode.PerField, LfBurstsDefault, LfSilenceDefault);
    public static CardSwitchSettings Default(bool hf) => hf ? DefaultHf : DefaultLf;

    public CardSwitchSettings Normalize(bool hf) => new(
        Enum.IsDefined(Mode) ? Mode : CardSwitchMode.PerField,
        hf ? Math.Clamp(TimingPrimary, HfDwellMin, HfDwellMax) : Math.Clamp(TimingPrimary, LfBurstsMin, LfBurstsMax),
        Math.Clamp(SilenceSteps, 0, MaxSilenceSteps));

    public bool IsValid(bool hf) =>
        Enum.IsDefined(Mode) &&
        (hf ? TimingPrimary is >= HfDwellMin and <= HfDwellMax : TimingPrimary is >= LfBurstsMin and <= LfBurstsMax) &&
        SilenceSteps is >= 0 and <= MaxSilenceSteps;
}

/// <summary>Per-card identity metadata stored alongside profile pages (GUID + optional RGB color + UTF-8 name up to 32 bytes).</summary>
public sealed record ProfileMetadata(Guid? CardId, string Name, string? Color = null)
{
    public const byte FlagGuid = 0x01;
    public const byte FlagColor = 0x02;
    public const int MaxNameUtf8Bytes = 32;
    public static readonly ProfileMetadata Empty = new(null, string.Empty);

    public bool HasGuid => CardId is { } g && g != Guid.Empty;
    public bool HasColor => NormalizeColor(Color) is not null;
    public bool IsEmpty => !HasGuid && string.IsNullOrEmpty(Name) && !HasColor;

    public static string? NormalizeColor(string? color)
    {
        if (string.IsNullOrWhiteSpace(color)) return null;
        var norm = CardSave.NormalizeColor(color);
        return string.Equals(norm, "#000000", StringComparison.Ordinal) ? null : norm;
    }

    public static ProfileMetadata FromCard(CardSave card)
    {
        var id = Guid.TryParse(card.Id, out var parsed) && parsed != Guid.Empty ? parsed : Guid.NewGuid();
        return new ProfileMetadata(id, ClampName(card.Name), NormalizeColor(card.Color));
    }

    public static ProfileMetadata EnsureGuid(ProfileMetadata? meta, string fallbackName = "", string? fallbackColor = null)
    {
        var id = meta?.CardId is { } g && g != Guid.Empty ? g : Guid.NewGuid();
        var name = ClampName(string.IsNullOrWhiteSpace(meta?.Name) ? fallbackName : meta!.Name);
        var color = NormalizeColor(meta?.Color) ?? NormalizeColor(fallbackColor);
        return new ProfileMetadata(id, name, color);
    }

    public static string ClampName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var trimmed = name.Trim();
        if (Encoding.UTF8.GetByteCount(trimmed) <= MaxNameUtf8Bytes) return trimmed;
        var sb = new StringBuilder();
        var bytes = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            var runeBytes = rune.Utf8SequenceLength;
            if (bytes + runeBytes > MaxNameUtf8Bytes) break;
            sb.Append(rune);
            bytes += runeBytes;
        }
        return sb.ToString();
    }

    public static byte[] EncodePage(IReadOnlyList<ProfileMetadata> entries, bool includeColor = true)
    {
        var result = new List<byte>(entries.Count * 32);
        foreach (var entry in entries)
        {
            var hasGuid = entry.HasGuid;
            var color = includeColor ? NormalizeColor(entry.Color) : null;
            var hasColor = color is not null;
            byte flags = 0;
            if (hasGuid) flags |= FlagGuid;
            if (hasColor) flags |= FlagColor;
            result.Add(flags);
            if (hasGuid) result.AddRange(entry.CardId!.Value.ToByteArray());
            if (hasColor) result.AddRange(Convert.FromHexString(color!.AsSpan(1)));
            var nameBytes = Encoding.UTF8.GetBytes(ClampName(entry.Name));
            result.Add((byte)nameBytes.Length);
            result.AddRange(nameBytes);
        }
        return result.ToArray();
    }

    public static ProfileMetadata[] DecodePage(ReadOnlySpan<byte> packed, int count)
    {
        var result = new ProfileMetadata[count];
        var offset = 0;
        for (var i = 0; i < count; i++)
        {
            if (offset >= packed.Length) throw new InvalidDataException("Truncated profile metadata entry.");
            var flags = packed[offset++];
            if ((flags & ~(FlagGuid | FlagColor)) != 0) throw new InvalidDataException("Invalid profile metadata flags.");
            Guid? id = null;
            if ((flags & FlagGuid) != 0)
            {
                if (packed.Length - offset < 16) throw new InvalidDataException("Truncated profile metadata GUID.");
                var parsed = new Guid(packed.Slice(offset, 16));
                id = parsed == Guid.Empty ? null : parsed;
                offset += 16;
            }
            string? color = null;
            if ((flags & FlagColor) != 0)
            {
                if (packed.Length - offset < 3) throw new InvalidDataException("Truncated profile metadata color.");
                var rgb = packed.Slice(offset, 3);
                offset += 3;
                if ((rgb[0] | rgb[1] | rgb[2]) != 0)
                    color = "#" + Convert.ToHexString(rgb);
            }
            if (offset >= packed.Length) throw new InvalidDataException("Truncated profile metadata name length.");
            var nameLen = packed[offset++];
            if (nameLen > MaxNameUtf8Bytes || packed.Length - offset < nameLen)
                throw new InvalidDataException("Invalid profile metadata name length.");
            var name = nameLen == 0 ? string.Empty : Encoding.UTF8.GetString(packed.Slice(offset, nameLen));
            offset += nameLen;
            result[i] = new ProfileMetadata(id, name, color);
        }
        if (offset != packed.Length) throw new InvalidDataException("Trailing bytes in profile metadata page.");
        return result;
    }
}

/// <summary>A persistent HF profile. A zero key requests a new immutable record when saving a list.</summary>
public sealed record StoredHfCard(ushort Key, HfCompactCard Card, ProfileMetadata? Meta = null)
{
    public int FlashBytes => HfCompactCodec.EstimateFlashBytes(Card);
    public StoredHfCard AsNewRecord() => this with { Key = 0 };
}

/// <summary>Stored HF card list with configurable switching mode (Each tap, In the field, or Manual).</summary>
public sealed record HfCardList(StoredHfCard[] Cards, int SelectedIndex = 0, uint Revision = 0, bool IsStored = true,
    CardSwitchSettings? Switch = null)
{
    public CardSwitchSettings EffectiveSwitch => Switch ?? CardSwitchSettings.DefaultHf;
    public SlotEmulatorSettings? Emulator { get; init; }
}

/// <summary>Stored LF card list with independent carrier frequencies and switching mode.</summary>
public sealed record LfCardList(LfCycleCard[] Cards, int SelectedIndex = 0, uint Revision = 0,
    CardSwitchSettings? Switch = null, ProfileMetadata[]? Metadata = null)
{
    public CardSwitchSettings EffectiveSwitch => Switch ?? CardSwitchSettings.DefaultLf;
}

public sealed record CardProfilePosition(int SelectedIndex, int Count, bool IsEmulating, uint Revision);
public sealed record HfProfileHeader(ushort Key, TagSpecificType Type, byte[] Uid, byte[] Atqa, byte Sak, uint FlashBytes,
    ProfileMetadata? Meta = null);
public sealed record HfProfileIndex(HfProfileHeader[] Cards, int SelectedIndex, uint Revision, bool IsStored,
    CardSwitchSettings Switch, SlotEmulatorSettings? Emulator = null);

/// <summary>Existing records need only their key. New records require the complete card.</summary>
public sealed record HfProfileWrite(ushort Key, HfCompactCard? Card, ProfileMetadata? Meta);

public sealed record LfProfileSummary(TagSpecificType Type, byte[] Id, int FrequencyHz, ProfileMetadata? Meta = null);
public sealed record HfProfilesSummary(int Count, int SelectedIndex, uint FlashBytes, CardSwitchSettings? Switch = null)
{
    public CardSwitchSettings EffectiveSwitch => Switch ?? CardSwitchSettings.DefaultHf;
}

public static class StoredCardLists
{
    public const int PageCards = 32;
    public const int ManualMode = 2;
    public const int RootHeaderBytes = 16;

    public static void ValidateSelection(int count, int selected)
    {
        if (count > ushort.MaxValue || count < 0 || (count == 0 ? selected != 0 : selected < 0 || selected >= count))
            throw new ArgumentOutOfRangeException(nameof(selected));
    }

    /// <summary>The staging pages and final root written for a list snapshot.</summary>
    public static IReadOnlyList<int> ListRecordSizes(int count, bool hf)
    {
        ValidateSelection(count, 0);
        var sizes = new List<int>();
        for (var index = 0; index < count; index += PageCards)
            sizes.Add(Math.Min(PageCards, count - index) * (hf ? 2 : 22));
        sizes.Add(RootHeaderBytes + ((count + PageCards - 1) / PageCards) * 2);
        return sizes;
    }

    /// <summary>Legacy exports stored settings on each card. Use the selected card first, as on firmware upgrade.</summary>
    public static SlotEmulatorSettings ImportEmulatorSettings(HfCardList source)
    {
        if (source.Emulator is { } shared) return shared;
        var selected = source.Cards.ElementAtOrDefault(source.SelectedIndex)?.Card;
        var classic = selected?.Type.IsMifareClassic() == true ? selected
            : source.Cards.FirstOrDefault(card => card.Card.Type.IsMifareClassic())?.Card;
        var ultralight = selected?.Type.IsUltralight() == true ? selected
            : source.Cards.FirstOrDefault(card => card.Card.Type.IsUltralight())?.Card;
        return new SlotEmulatorSettings(classic is null ? null : HfCompactCodec.ReadMf1Settings(classic),
            ultralight is null ? null : HfCompactCodec.ReadMf0Settings(ultralight));
    }

    /// <summary>Reuses identical target records during import without carrying keys between slots.</summary>
    public static HfCardList ReuseHfRecords(HfCardList source, HfCardList? target)
    {
        if (target?.Emulator is not null)
            source = source with { Emulator = ImportEmulatorSettings(source) };
        var available = new Dictionary<string, Queue<ushort>>(StringComparer.Ordinal);
        foreach (var profile in target?.Cards ?? [])
        {
            var encoded = Convert.ToBase64String(HfCompactCodec.Encode(profile.Card));
            if (!available.TryGetValue(encoded, out var keys)) available.Add(encoded, keys = new Queue<ushort>());
            keys.Enqueue(profile.Key);
        }
        var cards = source.Cards.Select(profile =>
        {
            var card = target?.Emulator is null ? profile.Card : HfCompactCodec.WithoutEmulatorSettings(profile.Card);
            var encoded = Convert.ToBase64String(HfCompactCodec.Encode(card));
            var key = available.TryGetValue(encoded, out var keys) && keys.Count > 0 ? keys.Dequeue() : (ushort)0;
            return profile with { Key = key };
        }).ToArray();
        return source with { Cards = cards, Revision = target?.Revision ?? 0, IsStored = true };
    }

    public static CardSave ToCardSave(HfCompactCard card, ProfileMetadata? meta = null)
    {
        var result = new CardSave
        {
            Tag = card.Type, Uid = card.Uid.ToArray(), Atqa = card.Atqa.ToArray(), Sak = card.Sak, Ats = card.Ats.ToArray(),
            Name = !string.IsNullOrWhiteSpace(meta?.Name) ? meta.Name : $"{card.Type.DisplayName()} {Convert.ToHexString(card.Uid)}",
        };
        if (meta?.CardId is { } guid && guid != Guid.Empty) result.Id = guid.ToString();
        if (ProfileMetadata.NormalizeColor(meta?.Color) is { } color) result.Color = color;
        var unit = card.Type.IsMifareClassic() ? 16 : card.Type.IsUltralight() ? 4 : 0;
        var memoryBytes = card.Type.IsUltralight() ? card.Type.UltralightPages() * 4 : card.Payload.Length;
        if (unit != 0)
            for (var i = 0; i < memoryBytes; i += unit) result.Data.Add(card.Payload.AsSpan(i, unit).ToArray());
        if (card.Type.HasUltralightCounters())
        {
            result.Extra.UltralightVersion = card.Payload.AsSpan(card.Payload.Length - 40, 8).ToArray();
            result.Extra.UltralightSignature = card.Payload.AsSpan(card.Payload.Length - 32, 32).ToArray();
            var counters = card.Type is TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21 ? 3 : 1;
            for (var i = 0; i < counters; i++)
            {
                var offset = card.Payload.Length - 40 - counters * 4 + i * 4;
                result.Extra.UltralightCounters.Add(card.Payload[offset] | (card.Payload[offset + 1] << 8) | (card.Payload[offset + 2] << 16));
            }
        }
        return result;
    }
}
