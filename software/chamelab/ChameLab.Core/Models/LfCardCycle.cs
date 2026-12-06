using System;
using System.Buffers.Binary;
using System.Linq;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>A card the LF side cycles through: an emulated LF slot type, its emulator data and optional carrier frequency.</summary>
public sealed record LfCycleCard(TagSpecificType Type, byte[] Id, int FrequencyHz = LfFrequencies.DefaultHz)
{
    /// <summary>Slot types whose card can cycle with others: every emulated LF type.</summary>
    public static bool CanCycle(TagSpecificType slotType) =>
        ChameleonClient.SlotTypeFor(slotType) == slotType && slotType.LfIdLength() > 0;

    public int EffectiveFrequencyHz => LfFrequencies.Normalize(FrequencyHz);

    public bool IsValid => CanCycle(Type) && Id.Length == Type.LfIdLength() && LfFrequencies.IsValid(EffectiveFrequencyHz);

    public bool SameAs(LfCycleCard other) =>
        Type == other.Type &&
        EffectiveFrequencyHz == other.EffectiveFrequencyHz &&
        Id.AsSpan().SequenceEqual(other.Id);
}

/// <summary>How the device switches between the cards of an LF list.</summary>
public enum LfCycleMode : byte
{
    /// <summary>The next card on each appearance of the reader's field: one steady card per tap.</summary>
    PerField = 0,
    /// <summary>The cards in turn while the field is present, resuming from the last one sent.</summary>
    WhilePresent = 1,
}

/// <summary>
/// Additional LF cards of any emulated type; the slot's own card is always first. How the cards
/// are switched is <see cref="Mode"/>; <see cref="Bursts"/> per card and <see cref="GapSteps"/>
/// (100 ms) of silence between cards apply to <see cref="LfCycleMode.WhilePresent"/>.
/// </summary>
public sealed record LfCardCycle(LfCycleCard[] Extras)
{
    public LfCycleMode Mode { get; init; }
    public int Bursts { get; init; } = 1;
    public int GapSteps { get; init; }
    public int PrimaryFrequencyHz { get; init; } = LfFrequencies.DefaultHz;

    public const int MaxBursts = 10;
    public const int MaxGapSteps = 30;
    /// <summary>One slot's mode on the wire: mode, bursts, silence.</summary>
    public const int ModeSize = 3;
    public const int FrequencySize = 4;
    public const int MaxCards = 1 + MaxExtras;
    public const int AllFrequenciesEntrySize = 1 + MaxCards * FrequencySize;

    /// <summary>Largest LF emulator data; each card is zero-padded to it on the wire.</summary>
    private const int MaxIdLength = 16;
    /// <summary>One extra card on the wire: tag type (u16, big-endian) and 16 data bytes.</summary>
    public const int EntrySize = 2 + MaxIdLength;
    private const int MaxExtras = 7;

    public int EffectivePrimaryFrequencyHz => LfFrequencies.Normalize(PrimaryFrequencyHz);

    public bool HasCustomFrequencies =>
        EffectivePrimaryFrequencyHz != LfFrequencies.DefaultHz ||
        Extras.Any(e => e.EffectiveFrequencyHz != LfFrequencies.DefaultHz);

    public int[] AllFrequenciesHz =>
        [EffectivePrimaryFrequencyHz, .. Extras.Select(e => e.EffectiveFrequencyHz)];

    public byte[] Encode()
    {
        if (Extras.Length > MaxExtras || Extras.Any(c => !c.IsValid))
            throw new ArgumentException("Invalid LF card cycle.");
        var data = new byte[1 + EntrySize * Extras.Length];
        data[0] = (byte)Extras.Length;
        for (var i = 0; i < Extras.Length; i++)
        {
            var o = 1 + EntrySize * i;
            data[o] = (byte)((ushort)Extras[i].Type >> 8);
            data[o + 1] = (byte)Extras[i].Type;
            Extras[i].Id.CopyTo(data, o + 2);
        }
        return data;
    }

    /// <summary>The frequency command payload (5902): [count:1][freq_hz:be32 * count].</summary>
    public static byte[] EncodeFrequencies(ReadOnlySpan<int> freqsHz)
    {
        if (freqsHz.Length is < 1 or > MaxCards)
            throw new ArgumentException("Invalid LF card count.");
        var data = new byte[1 + freqsHz.Length * FrequencySize];
        data[0] = (byte)freqsHz.Length;
        for (var i = 0; i < freqsHz.Length; i++)
        {
            var f = LfFrequencies.Normalize(freqsHz[i]);
            if (!LfFrequencies.IsValid(f))
                throw new ArgumentException($"Invalid LF frequency {f} Hz.");
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(1 + i * FrequencySize, FrequencySize), (uint)f);
        }
        return data;
    }

    public static int[] DecodeFrequencies(ReadOnlySpan<byte> data)
    {
        if (data.Length == 0 || data.Length % FrequencySize != 0 || data.Length / FrequencySize > MaxCards)
            throw new ArgumentException("Invalid LF frequency response.");
        var result = new int[data.Length / FrequencySize];
        for (var i = 0; i < result.Length; i++)
        {
            var f = checked((int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i * FrequencySize, FrequencySize)));
            f = LfFrequencies.Normalize(f);
            if (!LfFrequencies.IsValid(f)) throw new ArgumentException("Invalid LF frequency response.");
            result[i] = f;
        }
        return result;
    }

    public static int[]?[] DecodeAllFrequencies(byte[] data)
    {
        if (data.Length == 0 || data.Length % AllFrequenciesEntrySize != 0)
            throw new ArgumentException("Invalid LF all-frequencies response.");
        var result = new int[]?[data.Length / AllFrequenciesEntrySize];
        for (var slot = 0; slot < result.Length; slot++)
        {
            var e = data.AsSpan(slot * AllFrequenciesEntrySize, AllFrequenciesEntrySize);
            var count = e[0];
            if (count == 0) continue;
            if (count > MaxCards) throw new ArgumentException("Invalid LF all-frequencies response.");
            result[slot] = DecodeFrequencies(e.Slice(1, count * FrequencySize));
        }
        return result;
    }

    public LfCardCycle WithFrequencies(ReadOnlySpan<int> freqsHz)
    {
        if (freqsHz.Length == 0) return this;
        var primary = LfFrequencies.Normalize(freqsHz[0]);
        var extras = new LfCycleCard[Extras.Length];
        for (var i = 0; i < Extras.Length; i++)
        {
            var f = i + 1 < freqsHz.Length ? LfFrequencies.Normalize(freqsHz[i + 1]) : LfFrequencies.DefaultHz;
            extras[i] = Extras[i] with { FrequencyHz = f };
        }
        return this with { PrimaryFrequencyHz = primary, Extras = extras };
    }

    /// <summary>The mode command payload (5910).</summary>
    public byte[] EncodeMode()
    {
        if (!Enum.IsDefined(Mode) || Bursts is < 1 or > MaxBursts || GapSteps is < 0 or > MaxGapSteps)
            throw new ArgumentException("Invalid LF card cycle mode.");
        return [(byte)Mode, (byte)Bursts, (byte)GapSteps];
    }

    /// <summary>This cycle with the mode from a 5911 reply or a 5912 entry.</summary>
    public LfCardCycle WithMode(ReadOnlySpan<byte> data)
    {
        if (data.Length != ModeSize || data[0] > (byte)LfCycleMode.WhilePresent || data[1] is < 1 or > MaxBursts || data[2] > MaxGapSteps)
            throw new ArgumentException("Invalid LF card cycle mode response.");
        return this with { Mode = (LfCycleMode)data[0], Bursts = data[1], GapSteps = data[2] };
    }

    public static LfCardCycle Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 1 || data[0] > MaxExtras || data.Length != 1 + EntrySize * data[0])
            throw new ArgumentException("Invalid LF card cycle response.");
        var extras = new LfCycleCard[data[0]];
        for (var i = 0; i < extras.Length; i++)
        {
            var entry = data.Slice(1 + EntrySize * i, EntrySize);
            var type = (TagSpecificType)((entry[0] << 8) | entry[1]);
            if (!LfCycleCard.CanCycle(type)) throw new ArgumentException("Invalid LF card cycle response.");
            extras[i] = new LfCycleCard(type, entry.Slice(2, type.LfIdLength()).ToArray());
        }
        return new LfCardCycle(extras);
    }

    /// <summary>Size of one slot's entry in the all-slots reply (type, own card, cycle zero-padded to seven cards).</summary>
    public const int AllCyclesEntrySize = 2 + MaxIdLength + 1 + EntrySize * MaxExtras;

    /// <summary>Decodes the all-slots reply: one entry per slot, null where the slot has no emulated LF card.</summary>
    public static LfCardCycle?[] DecodeAll(byte[] data)
    {
        if (data.Length == 0 || data.Length % AllCyclesEntrySize != 0)
            throw new ArgumentException("Invalid LF card cycles response.");
        var result = new LfCardCycle?[data.Length / AllCyclesEntrySize];
        for (var slot = 0; slot < result.Length; slot++)
        {
            var e = data.AsSpan(slot * AllCyclesEntrySize, AllCyclesEntrySize);
            if (e[0] == 0 && e[1] == 0) continue;
            var count = e[2 + MaxIdLength];
            if (count > MaxExtras) throw new ArgumentException("Invalid LF card cycles response.");
            result[slot] = Decode(e.Slice(2 + MaxIdLength, 1 + EntrySize * count));
        }
        return result;
    }

    /// <summary>The same mode, frequencies and cards in the same order (records compare the card arrays by reference).</summary>
    public bool SameAs(LfCardCycle other) =>
        Mode == other.Mode && Bursts == other.Bursts && GapSteps == other.GapSteps &&
        EffectivePrimaryFrequencyHz == other.EffectivePrimaryFrequencyHz &&
        Extras.Length == other.Extras.Length && Extras.Zip(other.Extras).All(p => p.First.SameAs(p.Second));
}

/// <summary>Current 0-based card index and total card count of an LF slot on the device.</summary>
public readonly record struct LfCyclePosition(int Index, int Count, bool IsEmulating)
{
    public static LfCyclePosition Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != 3 || data[1] is < 1 or > LfCardCycle.MaxCards || data[0] >= data[1] || data[2] > 1)
            throw new ArgumentException("Invalid LF cycle position response.");
        return new(data[0], data[1], data[2] != 0);
    }
}
