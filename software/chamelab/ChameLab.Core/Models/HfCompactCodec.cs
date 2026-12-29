using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>The complete persistent fields of one HF emulator profile.</summary>
public sealed record HfCompactCard(
    TagSpecificType Type, byte[] Uid, byte[] Atqa, byte Sak, byte[] Ats,
    byte[] Configuration, byte[] StaticNonce, byte[] Payload);

/// <summary>Portable v1 HF flash representation, shared with hf_compact_record.c.</summary>
public static class HfCompactCodec
{
    public const int MaxRecordBytes = 4416;
    private static ReadOnlySpan<int> NtagPages => [56, 146, 242, 16, 48, 33, 54, 31, 52];
    private static ReadOnlySpan<int> ConfigPages => [41, 131, 227, 0, 0, 16, 37, 16, 37];
    private static ReadOnlySpan<byte> VersionSizes => [15, 17, 19, 0, 0, 11, 14, 11, 14];
    private static ReadOnlySpan<byte> Trailer => [255, 255, 255, 255, 255, 255, 255, 7, 128, 105, 255, 255, 255, 255, 255, 255];

    private static bool Classic(TagSpecificType type) => (ushort)type is >= 1000 and <= 1003;
    private static bool Ntag(TagSpecificType type) => (ushort)type is >= 1100 and <= 1108;

    public static Mf1EmulatorSettings ReadMf1Settings(HfCompactCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!Classic(card.Type) || card.Configuration.Length != 4 || card.StaticNonce.Length != 4)
            throw new ArgumentException("Not a MIFARE Classic HF profile.", nameof(card));
        return ReadMf1Settings(card.Configuration[0], card.Configuration[1], BinaryPrimitives.ReadUInt32BigEndian(card.StaticNonce));
    }

    internal static Mf1EmulatorSettings ReadMf1Settings(byte rawWrite, byte flags, uint staticNonce)
    {
        var writeMode = (EmulatorWriteMode)(rawWrite == 4 ? 3 : Math.Clamp(rawWrite, (byte)0, (byte)3));
        var rawPrng = (flags >> 5) & 0x03;
        var prng = rawPrng <= 2 ? (MifareClassicPrngType)rawPrng : MifareClassicPrngType.Weak;
        return new Mf1EmulatorSettings(
            Gen1a: (flags & 0x02) != 0,
            Gen2: (flags & 0x08) != 0,
            BlockAntiColl: (flags & 0x01) != 0,
            Detection: (flags & 0x04) != 0,
            WriteMode: writeMode,
            Prng: prng,
            FieldOffReset: (flags & 0x10) != 0,
            StaticNonce: staticNonce);
    }

    public static HfCompactCard WithMf1Settings(HfCompactCard card, Mf1EmulatorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(settings);
        if (!Classic(card.Type) || card.Configuration.Length != 4 || card.StaticNonce.Length != 4)
            return card;
        var cfg = card.Configuration.ToArray();
        var nonce = card.StaticNonce.ToArray();
        cfg[0] = (byte)settings.WriteMode;
        var prng = settings.Prng ?? (MifareClassicPrngType)Math.Clamp((card.Configuration[1] >> 5) & 0x03, 0, 2);
        var fieldOff = settings.FieldOffReset ?? ((card.Configuration[1] & 0x10) != 0);
        cfg[1] = (byte)(
            (settings.BlockAntiColl ? 0x01 : 0) |
            (settings.Gen1a ? 0x02 : 0) |
            (settings.Detection ? 0x04 : 0) |
            (settings.Gen2 ? 0x08 : 0) |
            (fieldOff ? 0x10 : 0) |
            (((int)prng & 0x03) << 5));
        if (settings.StaticNonce is { } staticNonce)
            BinaryPrimitives.WriteUInt32BigEndian(nonce, staticNonce);
        if (cfg.SequenceEqual(card.Configuration) && nonce.SequenceEqual(card.StaticNonce))
            return card;
        return card with { Configuration = cfg, StaticNonce = nonce };
    }

    public static Mf0EmulatorSettings ReadMf0Settings(HfCompactCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!Ntag(card.Type) || card.Configuration.Length != 4)
            throw new ArgumentException("Not an Ultralight / NTAG HF profile.", nameof(card));
        return ReadMf0Settings(card.Configuration[0]);
    }

    internal static Mf0EmulatorSettings ReadMf0Settings(byte flags)
    {
        var rawWrite = (flags >> 1) & 0x07;
        var writeMode = (EmulatorWriteMode)(rawWrite == 4 ? 3 : Math.Clamp(rawWrite, 0, 3));
        return new Mf0EmulatorSettings(
            UidMagic: (flags & 0x01) != 0,
            WriteMode: writeMode,
            Detection: (flags & 0x10) != 0);
    }

    public static HfCompactCard WithMf0Settings(HfCompactCard card, Mf0EmulatorSettings settings)
    {
        ArgumentNullException.ThrowIfNull(card);
        ArgumentNullException.ThrowIfNull(settings);
        if (!Ntag(card.Type) || card.Configuration.Length != 4)
            return card;
        var cfg = card.Configuration.ToArray();
        var detection = settings.Detection ?? ((card.Configuration[0] & 0x10) != 0);
        cfg[0] = (byte)(
            (settings.UidMagic ? 0x01 : 0) |
            (((int)settings.WriteMode & 0x07) << 1) |
            (detection ? 0x10 : 0) |
            (card.Configuration[0] & 0xE0));
        cfg[3] = 0;
        if (cfg.SequenceEqual(card.Configuration))
            return card;
        return card with { Configuration = cfg };
    }

    public static HfCompactCard WithoutEmulatorSettings(HfCompactCard card)
    {
        if (Classic(card.Type))
            return card with { Configuration = [0, 32, card.Configuration[2], card.Configuration[3]], StaticNonce = new byte[4] };
        if (Ntag(card.Type))
            return card with { Configuration = [(byte)(card.Configuration[0] & 0xe0), card.Configuration[1], card.Configuration[2], 0] };
        return card;
    }

    public static int MemorySize(TagSpecificType type)
    {
        if (Classic(type)) return ((ushort)type - 1000) switch { 0 => 320, 1 => 1024, 2 => 2048, _ => 4096 };
        return Ntag(type) ? NtagPages[(ushort)type - 1100] * 4 : 0;
    }

    public static byte[] DefaultMemory(TagSpecificType type)
    {
        var length = MemorySize(type);
        if (length == 0) throw new ArgumentException("Unsupported memory type.", nameof(type));
        var memory = new byte[length];
        if (Classic(type))
        {
            for (var block = 0; block < length / 16; block++)
                if ((block < 128 && block % 4 == 3) || (block >= 128 && block % 16 == 15))
                    Trailer.CopyTo(memory.AsSpan(block * 16));
            return memory;
        }
        var index = (ushort)type - 1100;
        ReadOnlySpan<byte> firstPages = [4, 104, 149, 113, 250, 92, 100, 128, 66, 72, 15, 224];
        firstPages.CopyTo(memory);
        if ((ushort)type is >= 1103 and <= 1106) memory[10] = memory[11] = 0;
        var cfg = ConfigPages[index];
        if (cfg != 0)
        {
            memory[cfg * 4 + 3] = 255;
            memory.AsSpan((cfg + 2) * 4, 4).Fill(255);
            if ((ushort)type is 1105 or 1106) memory[(cfg + 1) * 4 + 1] = 5;
            if ((ushort)type <= 1102) memory[cfg * 4] = 4;
        }
        if ((ushort)type == 1104)
        {
            memory[42 * 4] = 48;
            ReadOnlySpan<byte> key = [73, 69, 77, 75, 65, 69, 82, 66, 33, 78, 65, 67, 85, 79, 89, 70];
            key.CopyTo(memory.AsSpan(44 * 4));
        }
        if (VersionSizes[index] != 0)
        {
            var version = memory.AsSpan(length - 40, 8);
            version[1] = 4;
            version[2] = (byte)((ushort)type is 1105 or 1106 ? 3 : 4);
            version[3] = (byte)((ushort)type >= 1107 ? 1 : 2);
            version[4] = 1;
            version[6] = VersionSizes[index];
            version[7] = 3;
        }
        return memory;
    }

    public static int EstimateFlashBytes(HfCompactCard card) => 12 + ((Encode(card).Length + 3) & ~3);

    /// <summary>Creates a fresh profile from a library card, using the emulator's factory settings.</summary>
    public static HfCompactCard FromCardSave(CardSave card)
    {
        ArgumentNullException.ThrowIfNull(card);
        var result = BuildCompactCard(card);
        _ = Encode(result);
        return result;
    }

    /// <summary>
    /// Returns a copy of <paramref name="card"/> padded with emulator factory defaults for missing
    /// memory blocks, ATQA, and Ultralight metadata, strictly for comparing against a slot image.
    /// The input card is never mutated and is returned directly when already slot-complete.
    /// </summary>
    public static CardSave NormalizeForSlotComparison(CardSave card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.Tag.SenseType() != TagSenseType.Hf) return card;
        var type = ChameleonClient.SlotTypeFor(card.Tag);
        var memorySize = MemorySize(type);
        if (memorySize == 0)
        {
            if (type is TagSpecificType.Hf14a4 or TagSpecificType.Seos && card.Atqa.Length != 2)
            {
                return new CardSave
                {
                    Id = card.Id,
                    Name = card.Name,
                    Tag = type,
                    Uid = card.Uid.ToArray(),
                    Sak = card.Sak,
                    Atqa = [4, 0],
                    Ats = card.Ats.ToArray(),
                    Data = card.Data.Select(b => b.ToArray()).ToList(),
                };
            }
            return card;
        }
        if (IsAlreadySlotNormalized(card, type, memorySize)) return card;
        var unit = Classic(type) ? 16 : 4;
        var maxUnits = memorySize / unit;
        for (var i = 0; i < card.Data.Count && i < maxUnits; i++)
            if (card.Data[i].Length != 0 && card.Data[i].Length != unit)
                return card;
        if (Ntag(type) && (ushort)type is not (1103 or 1104))
        {
            var counters = (ushort)type is 1105 or 1106 ? 3 : 1;
            for (var i = 0; i < Math.Min(counters, card.Extra.UltralightCounters.Count); i++)
                if (card.Extra.UltralightCounters[i] is < 0 or > 0xFFFFFF)
                    return card;
        }
        return StoredCardLists.ToCardSave(BuildCompactCard(card));
    }

    private static bool IsAlreadySlotNormalized(CardSave card, TagSpecificType type, int memorySize)
    {
        if (card.Atqa.Length != 2) return false;
        if (Classic(type))
        {
            if (card.Data.Count != memorySize / 16) return false;
            if (card.Extra.UnknownKeyA.Count != 0 || card.Extra.UnknownKeyB.Count != 0) return false;
            if (card.Extra.UltralightVersion.Length != 0 || card.Extra.UltralightSignature.Length != 0
                || card.Extra.UltralightCounters.Count != 0) return false;
            foreach (var block in card.Data)
                if (block.Length != 16) return false;
            return true;
        }
        if (card.Data.Count != type.UltralightPages()) return false;
        foreach (var page in card.Data)
            if (page.Length != 4) return false;
        if (type.HasUltralightCounters())
        {
            var counters = type is TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21 ? 3 : 1;
            return card.Extra.UltralightVersion.Length == 8
                && card.Extra.UltralightSignature.Length == 32
                && card.Extra.UltralightCounters.Count == counters;
        }
        return card.Extra.UltralightVersion.Length == 0
            && card.Extra.UltralightSignature.Length == 0
            && card.Extra.UltralightCounters.Count == 0;
    }

    private static HfCompactCard BuildCompactCard(CardSave card)
    {
        var type = ChameleonClient.SlotTypeFor(card.Tag);
        byte[] configuration = [0, 0, 0, 0];
        byte[] nonce = [1, 2, 3, 4];
        byte[] payload;
        if (MemorySize(type) != 0)
        {
            payload = DefaultMemory(type);
            var unit = Classic(type) ? 16 : 4;
            if (Classic(type))
            {
                configuration[1] = 32;
                ReadOnlySpan<byte> block0 = [222, 173, 190, 239, 34, 8, 4, 0, 1, 119, 162, 204, 53, 175, 165, 29];
                block0.CopyTo(payload);
                if (card.Extra.MifareInfo?.Prng is { } prng)
                {
                    configuration[1] = (byte)((int)prng << 5);
                    if (card.Extra.MifareInfo.StaticNonce is { } staticNonce)
                        BinaryPrimitives.WriteUInt32BigEndian(nonce, staticNonce);
                }
            }
            for (var i = 0; i < card.Data.Count && i < payload.Length / unit; i++)
            {
                if (card.Data[i].Length == 0) continue;
                if (card.Data[i].Length != unit) throw new ArgumentException("Invalid card memory block.", nameof(card));
                card.Data[i].CopyTo(payload, i * unit);
            }
            if (Ntag(type) && (ushort)type is not (1103 or 1104))
            {
                if (card.Extra.UltralightVersion.Length == 8) card.Extra.UltralightVersion.CopyTo(payload, payload.Length - 40);
                if (card.Extra.UltralightSignature.Length == 32) card.Extra.UltralightSignature.CopyTo(payload, payload.Length - 32);
                var counters = (ushort)type is 1105 or 1106 ? 3 : 1;
                for (var i = 0; i < Math.Min(counters, card.Extra.UltralightCounters.Count); i++)
                {
                    var value = card.Extra.UltralightCounters[i];
                    if (value is < 0 or > 0xFFFFFF) throw new ArgumentException("Invalid card counter.", nameof(card));
                    var offset = payload.Length - 40 - counters * 4 + i * 4;
                    payload[offset] = (byte)value; payload[offset + 1] = (byte)(value >> 8); payload[offset + 2] = (byte)(value >> 16);
                }
            }
        }
        else if ((ushort)type == 3000) payload = [0];
        else if ((ushort)type == 3001)
        {
            using var fields = new MemoryStream();
            fields.Write([2, 5, 0, 9, 3, 1, 7, 9, 0, 0, 0, 0, 0, 2, 255, 0, 7, 1, 2, 3, 4, 5, 6, 7, 7, 9]);
            fields.Write(new byte[48]);
            payload = fields.ToArray();
        }
        else throw new NotSupportedException("Unsupported HF profile type.");
        return new HfCompactCard(type, card.Uid.ToArray(), card.Atqa.Length == 2 ? card.Atqa.ToArray() : [4, 0],
            card.Sak, card.Ats.ToArray(), configuration, nonce, payload);
    }

    public static byte[] Encode(HfCompactCard card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (card.Uid.Length is not (4 or 7 or 10) || card.Atqa.Length != 2 || card.Ats.Length > 255 ||
            card.Configuration.Length != 4 || card.StaticNonce.Length != 4 || !PayloadValid(card.Type, card.Payload) ||
            !ConfigurationValid(card.Type, card.Configuration))
            throw new ArgumentException("Invalid HF profile.", nameof(card));
        using var stream = new MemoryStream(MaxRecordBytes);
        stream.Write([200, 1, (byte)((ushort)card.Type >> 8), (byte)card.Type, 0, (byte)card.Uid.Length]);
        stream.Write(card.Atqa);
        stream.WriteByte(card.Sak);
        stream.Write(card.Uid);
        stream.WriteByte((byte)card.Ats.Length);
        stream.Write(card.Ats);
        var mf1 = Classic(card.Type);
        if (!mf1 && !Ntag(card.Type))
        {
            stream.Write(card.Payload);
            return stream.ToArray();
        }
        stream.Write(card.Configuration);
        if (mf1) stream.Write(card.StaticNonce);
        var bitmapOffset = (int)stream.Position;
        stream.Write(new byte[8]);
        ulong bitmap = 0;
        var defaults = DefaultMemory(card.Type);
        var chunks = mf1 ? SectorCount(card.Type) : (card.Payload.Length + 15) / 16;
        var customBlock0 = false;
        for (var index = 0; index < chunks; index++)
        {
            var start = ChunkOffset(mf1, index);
            var length = ChunkLength(mf1, index, card.Payload.Length);
            var actual = card.Payload.AsSpan(start, length);
            var expected = defaults.AsSpan(start, length);
            if (actual.SequenceEqual(expected)) continue;
            if (mf1 && index == 0 && actual[16..].SequenceEqual(expected[16..]))
            {
                customBlock0 = true;
                stream.Write(actual[..16]);
                continue;
            }
            bitmap |= 1UL << index;
            stream.Write(actual);
        }
        var result = stream.ToArray();
        result[4] = (byte)(customBlock0 ? 1 : 0);
        BinaryPrimitives.WriteUInt64BigEndian(result.AsSpan(bitmapOffset), bitmap);
        return result;
    }

    public static HfCompactCard Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length is < 14 or > MaxRecordBytes + 3 || data[0] != 200 || data[1] != 1 || data[5] is not (4 or 7 or 10))
            throw InvalidRecord();
        var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(data[2..]);
        var uidLength = data[5];
        var offset = 10 + uidLength;
        if (offset > data.Length) throw InvalidRecord();
        var atqa = data.Slice(6, 2).ToArray();
        var sak = data[8];
        var uid = data.Slice(9, uidLength).ToArray();
        var atsLength = data[offset - 1];
        if (atsLength > data.Length - offset) throw InvalidRecord();
        var ats = data.Slice(offset, atsLength).ToArray();
        offset += atsLength;
        var configuration = new byte[4];
        var nonce = new byte[4];
        var memorySize = MemorySize(type);
        byte[] payload;
        var mf1 = Classic(type);
        if (memorySize != 0)
        {
            if ((mf1 ? 16 : 12) > data.Length - offset || data[4] > (mf1 ? 1 : 0)) throw InvalidRecord();
            data.Slice(offset, 4).CopyTo(configuration);
            offset += 4;
            if (mf1)
            {
                data.Slice(offset, 4).CopyTo(nonce);
                offset += 4;
            }
            var bitmap = BinaryPrimitives.ReadUInt64BigEndian(data[offset..]);
            offset += 8;
            var chunks = mf1 ? SectorCount(type) : (memorySize + 15) / 16;
            if ((bitmap >> chunks) != 0) throw InvalidRecord();
            payload = DefaultMemory(type);
            if (data[4] != 0)
            {
                if ((bitmap & 1) != 0 || 16 > data.Length - offset) throw InvalidRecord();
                data.Slice(offset, 16).CopyTo(payload);
                offset += 16;
            }
            for (var index = 0; index < chunks; index++)
            {
                if ((bitmap & (1UL << index)) == 0) continue;
                var length = ChunkLength(mf1, index, memorySize);
                if (length > data.Length - offset) throw InvalidRecord();
                data.Slice(offset, length).CopyTo(payload.AsSpan(ChunkOffset(mf1, index)));
                offset += length;
            }
        }
        else
        {
            if (data[4] != 0) throw InvalidRecord();
            var available = data.Length - offset;
            var size = -1;
            for (var padding = 0; padding <= 3 && padding <= available; padding++)
            {
                if (!PayloadValid(type, data.Slice(offset, available - padding))) continue;
                size = available - padding;
                break;
            }
            if (size < 0) throw InvalidRecord();
            payload = data.Slice(offset, size).ToArray();
            offset += size;
        }
        if (data.Length - offset > 3) throw InvalidRecord();
        foreach (var value in data[offset..]) if (value != 0) throw InvalidRecord();
        if (!ConfigurationValid(type, configuration)) throw InvalidRecord();
        return new HfCompactCard(type, uid, atqa, sak, ats, configuration, nonce, payload);
    }

    private static int SectorCount(TagSpecificType type) => ((ushort)type - 1000) switch { 0 => 5, 1 => 16, 2 => 32, _ => 40 };
    private static int ChunkOffset(bool mf1, int index) => !mf1 ? index * 16 : index < 32 ? index * 64 : 2048 + (index - 32) * 256;
    private static int ChunkLength(bool mf1, int index, int size) => Math.Min(size - ChunkOffset(mf1, index), mf1 ? index < 32 ? 64 : 256 : 16);
    private static InvalidDataException InvalidRecord() => new("Invalid compact HF record.");

    private static bool ConfigurationValid(TagSpecificType type, ReadOnlySpan<byte> config) =>
        Classic(type) ? config[0] <= 4 && (config[1] & 128) == 0 && ((config[1] >> 5) & 3) <= 2 :
        !Ntag(type) || (((config[0] >> 1) & 7) <= 4 && config[3] == 0);

    private static bool PayloadValid(TagSpecificType type, ReadOnlySpan<byte> data)
    {
        var memorySize = MemorySize(type);
        if (memorySize != 0) return data.Length == memorySize;
        if ((ushort)type == 3000)
        {
            if (data.IsEmpty || data[0] > 12) return false;
            var offset = 1;
            for (var i = 0; i < data[0]; i++)
            {
                if (offset >= data.Length) return false;
                var command = data[offset++];
                if (command > 16 || command > data.Length - offset) return false;
                offset += command;
                if (offset >= data.Length) return false;
                var response = data[offset++];
                if (response > 253 || response > data.Length - offset) return false;
                offset += response;
            }
            return offset == data.Length;
        }
        if ((ushort)type == 3001)
        {
            ReadOnlySpan<int> limits = [255, 32, 2, 16];
            var offset = 0;
            foreach (var limit in limits)
            {
                if (offset >= data.Length) return false;
                var count = data[offset++];
                if (count > limit || count > data.Length - offset) return false;
                offset += count;
            }
            return data.Length - offset == 50;
        }
        return false;
    }
}
