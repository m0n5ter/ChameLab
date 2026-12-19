using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>A persistent HF profile. A zero key requests a new immutable record when saving a list.</summary>
public sealed record StoredHfCard(ushort Key, HfCompactCard Card)
{
    public int FlashBytes => HfCompactCodec.EstimateFlashBytes(Card);
    public StoredHfCard AsNewRecord() => this with { Key = 0 };
}

/// <summary>Explicitly selected HF profiles. Reader activity never advances the selection.</summary>
public sealed record HfCardList(StoredHfCard[] Cards, int SelectedIndex = 0, uint Revision = 0, bool IsStored = true);

/// <summary>Explicitly selected LF profiles with independent carrier frequencies.</summary>
public sealed record LfCardList(LfCycleCard[] Cards, int SelectedIndex = 0, uint Revision = 0);

public sealed record CardProfilePosition(int SelectedIndex, int Count, bool IsEmulating, uint Revision);
public sealed record HfProfilesSummary(int Count, int SelectedIndex, uint FlashBytes);

public static class StoredCardLists
{
    public const int PageCards = 32;
    public const int ManualMode = 2;

    public static void ValidateSelection(int count, int selected)
    {
        if (count > ushort.MaxValue || count < 0 || (count == 0 ? selected != 0 : selected < 0 || selected >= count))
            throw new ArgumentOutOfRangeException(nameof(selected));
    }

    /// <summary>The staging pages and final root written for a manual list snapshot.</summary>
    public static IReadOnlyList<int> ListRecordSizes(int count, bool hf)
    {
        ValidateSelection(count, 0);
        var sizes = new List<int>();
        for (var index = 0; index < count; index += PageCards)
            sizes.Add(Math.Min(PageCards, count - index) * (hf ? 2 : 22));
        sizes.Add(12 + ((count + PageCards - 1) / PageCards) * 2);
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
