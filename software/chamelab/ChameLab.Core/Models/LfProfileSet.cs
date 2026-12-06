using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>One LF card identity and its independently stored timing profile.</summary>
public sealed record LfProfileCard(TagSpecificType Type, byte[] Id, LfEmulationProfile Profile)
{
    public bool IsValid => LfCycleCard.CanCycle(Type) && Id.Length == Type.LfIdLength() && Profile.IsValid();

    public bool SameIdentity(LfProfileCard other) => Type == other.Type && Id.AsSpan().SequenceEqual(other.Id);
}

/// <summary>
/// The ordered LF card list for one slot, with one timing profile per card. This is a separate,
/// versioned record from the existing LF cycle v4/v5 data.
/// </summary>
public sealed record LfProfileSet(LfProfileCard[] Cards)
{
    public const int MaxIdLength = 16;
    public const int MaxCards = 8;
    public const int HeaderSize = 12;
    public const int EntrySize = 2 + MaxIdLength + 1;
    public const int RecordSize = HeaderSize + MaxCards * EntrySize;
    public const int AllSlotsEntrySize = RecordSize;
    private const byte RecordVersion = 1;
    private static ReadOnlySpan<byte> Magic => "LFPR"u8;

    public static LfProfileSet Empty { get; } = new([]);

    public bool IsValid => Cards.Length <= MaxCards && Cards.All(c => c.IsValid) &&
        !Cards.SelectMany((card, index) => Cards.Take(index)
            .Where(other => other.SameIdentity(card))
            .Select(other => card.Profile != LfEmulationProfile.Standard || other.Profile != LfEmulationProfile.Standard))
            .Any(hasAmbiguousProfile => hasAmbiguousProfile);

    public byte[] Encode()
    {
        if (!IsValid) throw new ArgumentException("Invalid LF profile set.");
        var data = new byte[RecordSize];
        Magic.CopyTo(data);
        data[4] = RecordVersion;
        data[5] = (byte)Cards.Length;
        for (var i = 0; i < Cards.Length; i++)
        {
            var card = Cards[i];
            var offset = HeaderSize + i * EntrySize;
            data[offset] = (byte)((ushort)card.Type >> 8);
            data[offset + 1] = (byte)card.Type;
            card.Id.CopyTo(data, offset + 2);
            data[offset + 2 + MaxIdLength] = (byte)card.Profile;
        }
        BinaryPrimitivesEx.WriteUInt32BigEndian(data.AsSpan(8, 4), Crc32(data));
        return data;
    }

    public static LfProfileSet Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != RecordSize || !data[..4].SequenceEqual(Magic) || data[4] != RecordVersion ||
            data[6] != 0 || data[7] != 0 || BinaryPrimitivesEx.ReadUInt32BigEndian(data.Slice(8, 4)) != Crc32(data))
            throw new ArgumentException("Invalid LF profile set record.");
        var count = data[5];
        if (count > MaxCards) throw new ArgumentException("Invalid LF profile set count.");
        var cards = new LfProfileCard[count];
        for (var i = 0; i < count; i++)
        {
            var entry = data.Slice(HeaderSize + i * EntrySize, EntrySize);
            var type = (TagSpecificType)((entry[0] << 8) | entry[1]);
            var idLength = type.LfIdLength();
            if (idLength is <= 0 or > MaxIdLength || entry[2 + MaxIdLength] > (byte)LfEmulationProfile.KHz134_83 ||
                entry.Slice(2 + idLength, MaxIdLength - idLength).IndexOfAnyExcept((byte)0) >= 0)
                throw new ArgumentException("Invalid LF profile card entry.");
            cards[i] = new LfProfileCard(type, entry.Slice(2, idLength).ToArray(), (LfEmulationProfile)entry[2 + MaxIdLength]);
        }
        if (data.Slice(HeaderSize + count * EntrySize).IndexOfAnyExcept((byte)0) >= 0)
            throw new ArgumentException("Invalid LF profile set padding.");
        var result = new LfProfileSet(cards);
        if (!result.IsValid) throw new ArgumentException("Invalid LF profile set identities.");
        return result;
    }

    public static LfProfileSet[] DecodeAll(ReadOnlySpan<byte> data)
    {
        if (data.Length != 8 * AllSlotsEntrySize)
            throw new ArgumentException("Invalid LF profile sets response.");
        var result = new LfProfileSet[8];
        for (var i = 0; i < result.Length; i++)
            result[i] = Decode(data.Slice(i * AllSlotsEntrySize, AllSlotsEntrySize));
        return result;
    }

    public static LfProfileSet FromCard(CardSave card) => FromCards([card]);

    public static LfProfileSet FromCards(IEnumerable<CardSave> cards) => new(cards.Select(card =>
        new LfProfileCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid.ToArray(), card.LfEmulationProfile)).ToArray());

    public static LfProfileSet FromMainAndCycle(CardSave main, LfCardCycle? cycle) =>
        new([new LfProfileCard(ChameleonClient.SlotTypeFor(main.Tag), main.Uid.ToArray(), main.LfEmulationProfile),
            .. (cycle?.Extras ?? []).Select(card => new LfProfileCard(card.Type, card.Id.ToArray(), card.Profile))]);

    public bool SameAs(LfProfileSet other) => Cards.Length == other.Cards.Length &&
        Cards.Zip(other.Cards).All(pair => pair.First.SameIdentity(pair.Second) && pair.First.Profile == pair.Second.Profile);

    public bool SameIdentitiesInOrder(LfProfileSet other) => Cards.Length == other.Cards.Length &&
        Cards.Zip(other.Cards).All(pair => pair.First.SameIdentity(pair.Second));

    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        for (var i = 0; i < data.Length; i++)
        {
            if (i is >= 8 and < 12) continue;
            crc ^= data[i];
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return crc ^ 0xFFFFFFFF;
    }
}

internal static class BinaryPrimitivesEx
{
    public static void WriteUInt32BigEndian(Span<byte> destination, uint value)
    {
        destination[0] = (byte)(value >> 24);
        destination[1] = (byte)(value >> 16);
        destination[2] = (byte)(value >> 8);
        destination[3] = (byte)value;
    }

    public static uint ReadUInt32BigEndian(ReadOnlySpan<byte> source) =>
        ((uint)source[0] << 24) | ((uint)source[1] << 16) | ((uint)source[2] << 8) | source[3];
}
