using ChameLab.Models;
using ChameLab.Protocol;
using Lua;

namespace ChameLab.Plugins;

/// <summary>Validates and copies Lua card data before a slot upload or library save.</summary>
internal static class PluginCardInput
{
    public static CardSave Read(LuaTable input, bool forLibrary = false)
    {
        var name = Text(input, "name", "Lua card", 100);
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Card name cannot be empty.");
        var tagName = Text(input, "tag", "", 80);
        if (!Enum.TryParse<TagSpecificType>(tagName, out var tag) || !Enum.IsDefined(tag)
            || tag.ToString() != tagName || tag is TagSpecificType.Undefined or TagSpecificType.TagTypesLfEnd)
            throw new ArgumentException("Card tag must be an emulated tag name, such as Mifare1024 or Em410x.");
        var uid = Bytes(input, "uid", [], 16);
        if (tag.SenseType() == TagSenseType.Lf)
        {
            if (!new LfCycleCard(ChameleonClient.SlotTypeFor(tag), uid).IsValid)
                throw new ArgumentException("LF card ID has the wrong length for its tag type.");
        }
        else
        {
            if (uid.Length is not (4 or 7 or 10) || !forLibrary && uid.Length == 4 && uid[0] == 0x88
                || tag.IsUltralight() && uid.Length != 7 || tag.IsMifareClassic() && uid.Length == 10)
                throw new ArgumentException("HF UID must have 4, 7, or 10 bytes; MIFARE Classic requires 4 or 7 and Ultralight/NTAG requires 7. A 4-byte UID cannot start with 88.");
        }
        var defaultSak = tag switch
        {
            TagSpecificType.MifareMini => 0x09,
            TagSpecificType.Mifare1024 => 0x08,
            TagSpecificType.Mifare2048 => 0x10,
            TagSpecificType.Mifare4096 => 0x18,
            TagSpecificType.Hf14a4 or TagSpecificType.Seos => 0x20,
            _ => 0,
        };
        var sakValue = input["sak"];
        var sak = sakValue.Type == LuaValueType.Nil ? defaultSak : ReadSak(sakValue, forLibrary);
        if (!double.IsFinite(sak) || sak < 0 || sak > 255 || sak != Math.Truncate(sak))
            throw new ArgumentException("Card sak must be an integer from 0 to 255.");
        var atqa = Bytes(input, "atqa", [(byte)(0x04 | (uid.Length == 7 ? 0x40 : uid.Length == 10 ? 0x80 : 0)), 0], 2);
        if (atqa.Length != 2 && !(forLibrary && atqa.Length == 0))
            throw new ArgumentException("Card atqa must contain exactly 2 bytes.");
        var card = new CardSave
        {
            Name = name, Tag = tag, Uid = uid, Sak = (byte)sak, Atqa = atqa,
            Ats = Bytes(input, "ats", [], 254),
            Color = CardSave.NormalizeColor(Text(input, "color", CardSave.DefaultColor, 7)),
            Folder = forLibrary ? CardSave.NormalizeFolder(Text(input, "folder", "", 1024)) : "",
        };
        if (forLibrary)
        {
            ReadLibraryMemory(input, card);
            return card;
        }

        card.Data = BlankMemory.Create(tag, uid, (byte)sak, atqa);
        var hasDump = input["data_hex"].Type != LuaValueType.Nil;
        var hasBlocks = input["data"].Type != LuaValueType.Nil;
        if (hasDump && hasBlocks) throw new ArgumentException("Supply data_hex or data, not both.");
        if (hasDump || hasBlocks)
        {
            if (!BlankMemory.Supports(tag)) throw new ArgumentException("This card type has no editable block/page memory.");
            var blockSize = tag.IsMifareClassic() ? 16 : 4;
            if (hasDump)
            {
                var dump = Bytes(input, "data_hex", [], card.Data.Count * blockSize);
                if (dump.Length != card.Data.Count * blockSize)
                    throw new ArgumentException("data_hex must contain the complete dump for the selected tag type.");
                for (var i = 0; i < card.Data.Count; i++)
                    card.Data[i] = dump.AsSpan(i * blockSize, blockSize).ToArray();
            }
            else
            {
                var blocks = input["data"].Read<LuaTable>();
                var entries = blocks.Take(card.Data.Count + 1).ToArray();
                if (entries.Length > card.Data.Count || entries.Any(p => !p.Key.TryRead<double>(out var key)
                    || key < 1 || key > entries.Length || key != Math.Truncate(key)))
                    throw new ArgumentException("Card data must be a contiguous array of block/page hex strings, within the tag's memory size.");
                for (var i = 0; i < entries.Length; i++)
                {
                    var bytes = HexBytes(blocks[i + 1].Read<string>(), blockSize);
                    if (bytes.Length != blockSize) throw new ArgumentException($"Each card data entry must contain exactly {blockSize} bytes.");
                    card.Data[i] = bytes;
                }
            }
        }
        return card;
    }

    private static void ReadLibraryMemory(LuaTable input, CardSave card)
    {
        var classicBlocks = card.Tag.MifareClassicBlocks();
        var pageCount = card.Tag.UltralightPages();
        var blockSize = classicBlocks > 0 ? 16 : pageCount > 0 ? 4 : 0;
        var capacity = (classicBlocks + pageCount) * blockSize;
        var rows = input["blocks"];
        var data = input["data"];
        var hex = input["data_hex"];
        if ((rows.Type != LuaValueType.Nil ? 1 : 0) + (data.Type != LuaValueType.Nil ? 1 : 0)
            + (hex.Type != LuaValueType.Nil ? 1 : 0) > 1)
            throw new ArgumentException("Supply only one memory field: blocks, data, or data_hex.");

        if (hex.Type != LuaValueType.Nil)
        {
            var dump = HexBytes(hex.Read<string>(), capacity);
            if (capacity == 0 || dump.Length != capacity)
                throw new ArgumentException("data_hex must contain the complete dump for the selected tag type.");
            for (var offset = 0; offset < dump.Length; offset += blockSize)
                card.Data.Add(dump.AsSpan(offset, blockSize).ToArray());
        }
        else if (rows.Type != LuaValueType.Nil || data.Type != LuaValueType.Nil)
        {
            var fromSnapshot = rows.Type != LuaValueType.Nil;
            var inputRows = (fromSnapshot ? rows : data).Read<LuaTable>();
            var count = ArrayLength(inputRows, blockSize == 0 ? 0 : 256);
            for (var i = 0; i < count; i++)
            {
                var value = inputRows[i + 1];
                if (fromSnapshot)
                {
                    var row = value.Read<LuaTable>();
                    if (row["block"].Read<double>() != i)
                        throw new ArgumentException("Snapshot blocks must be in zero-based block order.");
                    value = row["hex"];
                }
                card.Data.Add(value.Type == LuaValueType.Nil ? [] : HexBytes(value.Read<string>(), blockSize));
            }
            if (card.Data.All(row => row.Length == 0)) card.Data.Clear();
        }

        if (classicBlocks > 0)
        {
            var sectorCount = MifareClassic.SectorCount(MifareClassic.FromSlotTagType(card.Tag));
            card.Extra.UnknownKeyA = Numbers(input["unknown_key_a"], sectorCount, sectorCount - 1);
            card.Extra.UnknownKeyB = Numbers(input["unknown_key_b"], sectorCount, sectorCount - 1);
        }
        if (pageCount > 0)
        {
            card.Extra.UltralightVersion = Bytes(input, "version", [], 8);
            card.Extra.UltralightSignature = Bytes(input, "signature", [], 32);
            if (card.Extra.UltralightVersion.Length is not (0 or 8) || card.Extra.UltralightSignature.Length is not (0 or 32))
                throw new ArgumentException("Expected an 8-byte version and a 32-byte signature when supplied.");
            card.Extra.UltralightCounters = Numbers(input["counters"], 3, 0xFFFFFF);
        }
    }

    private static int ArrayLength(LuaTable table, int max)
    {
        var entries = table.Take(max + 1).ToArray();
        if (entries.Length > max || entries.Any(p => !p.Key.TryRead<double>(out var key)
                || key < 1 || key > entries.Length || key != Math.Truncate(key)))
            throw new ArgumentException($"Expected a contiguous array of at most {max} entries.");
        return entries.Length;
    }

    private static List<int> Numbers(LuaValue value, int maxCount, int maxValue)
    {
        if (value.Type == LuaValueType.Nil) return [];
        var table = value.Read<LuaTable>();
        var count = ArrayLength(table, maxCount);
        var result = new List<int>(count);
        for (var i = 1; i <= count; i++)
        {
            var number = table[i].Read<double>();
            if (!double.IsFinite(number) || number < 0 || number > maxValue || number != Math.Truncate(number))
                throw new ArgumentException($"Expected an integer from 0 to {maxValue}.");
            result.Add((int)number);
        }
        return result;
    }

    private static string Text(LuaTable input, string key, string fallback, int max)
    {
        var value = input[key].Type == LuaValueType.Nil ? fallback : input[key].Read<string>();
        if (value.Length > max) throw new ArgumentException($"Card {key} is limited to {max} characters.");
        return value;
    }

    private static double ReadSak(LuaValue value, bool forLibrary)
    {
        if (!forLibrary || value.Type != LuaValueType.String) return value.Read<double>();
        var data = HexBytes(value.Read<string>(), 1);
        if (data.Length != 1) throw new ArgumentException("Card sak must contain exactly one byte.");
        return data[0];
    }

    private static byte[] Bytes(LuaTable input, string key, byte[] fallback, int max) =>
        input[key].Type == LuaValueType.Nil ? fallback : HexBytes(input[key].Read<string>(), max);

    private static byte[] HexBytes(string value, int max)
    {
        if (value.Length > max * 2) throw new ArgumentException($"Card byte buffer is limited to {max} bytes.");
        return Convert.FromHexString(value);
    }
}
