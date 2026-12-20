using System;
using System.Collections.Generic;
using System.Linq;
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

/// <summary>A persistent HF profile. A zero key requests a new immutable record when saving a list.</summary>
public sealed record StoredHfCard(ushort Key, HfCompactCard Card)
{
    public int FlashBytes => HfCompactCodec.EstimateFlashBytes(Card);
    public StoredHfCard AsNewRecord() => this with { Key = 0 };
}

/// <summary>Stored HF card list with configurable switching mode (Each tap, In the field, or Manual).</summary>
public sealed record HfCardList(StoredHfCard[] Cards, int SelectedIndex = 0, uint Revision = 0, bool IsStored = true,
    CardSwitchSettings? Switch = null)
{
    public CardSwitchSettings EffectiveSwitch => Switch ?? CardSwitchSettings.DefaultHf;
}

/// <summary>Stored LF card list with independent carrier frequencies and switching mode.</summary>
public sealed record LfCardList(LfCycleCard[] Cards, int SelectedIndex = 0, uint Revision = 0,
    CardSwitchSettings? Switch = null)
{
    public CardSwitchSettings EffectiveSwitch => Switch ?? CardSwitchSettings.DefaultLf;
}

public sealed record CardProfilePosition(int SelectedIndex, int Count, bool IsEmulating, uint Revision);
public sealed record HfProfileHeader(ushort Key, TagSpecificType Type, byte[] Uid, byte[] Atqa, byte Sak, uint FlashBytes);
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

    /// <summary>Reuses identical target records during import without carrying keys between slots.</summary>
    public static HfCardList ReuseHfRecords(HfCardList source, HfCardList? target)
    {
        var available = new Dictionary<string, Queue<ushort>>(StringComparer.Ordinal);
        foreach (var profile in target?.Cards ?? [])
        {
            var encoded = Convert.ToBase64String(HfCompactCodec.Encode(profile.Card));
            if (!available.TryGetValue(encoded, out var keys)) available.Add(encoded, keys = new Queue<ushort>());
            keys.Enqueue(profile.Key);
        }
        var cards = source.Cards.Select(profile =>
        {
            var encoded = Convert.ToBase64String(HfCompactCodec.Encode(profile.Card));
            var key = available.TryGetValue(encoded, out var keys) && keys.Count > 0 ? keys.Dequeue() : (ushort)0;
            return profile with { Key = key };
        }).ToArray();
        return source with { Cards = cards, Revision = target?.Revision ?? 0, IsStored = true };
    }

    public static CardSave ToCardSave(HfCompactCard card)
    {
        var result = new CardSave
        {
            Tag = card.Type, Uid = card.Uid.ToArray(), Atqa = card.Atqa.ToArray(), Sak = card.Sak, Ats = card.Ats.ToArray(),
            Name = $"{card.Type.DisplayName()} {Convert.ToHexString(card.Uid)}",
        };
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
