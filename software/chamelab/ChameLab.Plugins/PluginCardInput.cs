using ChameLab.Models;
using ChameLab.Protocol;
using Lua;

namespace ChameLab.Plugins;

/// <summary>Validates and copies a Lua-owned card before any slot mutation.</summary>
internal static class PluginCardInput
{
    public static CardSave Read(LuaTable input)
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
            if (uid.Length is not (4 or 7 or 10) || uid.Length == 4 && uid[0] == 0x88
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
        var sak = input["sak"].Type == LuaValueType.Nil ? defaultSak : input["sak"].Read<double>();
        if (!double.IsFinite(sak) || sak < 0 || sak > 255 || sak != Math.Truncate(sak))
            throw new ArgumentException("Card sak must be an integer from 0 to 255.");
        var atqa = Bytes(input, "atqa", [(byte)(0x04 | (uid.Length == 7 ? 0x40 : uid.Length == 10 ? 0x80 : 0)), 0], 2);
        if (atqa.Length != 2) throw new ArgumentException("Card atqa must contain exactly 2 bytes.");
        var card = new CardSave
        {
            Name = name, Tag = tag, Uid = uid, Sak = (byte)sak, Atqa = atqa,
            Ats = Bytes(input, "ats", [], 254),
            Color = CardSave.NormalizeColor(Text(input, "color", CardSave.DefaultColor, 7)),
            Data = BlankMemory.Create(tag, uid, (byte)sak, atqa),
        };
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

    private static string Text(LuaTable input, string key, string fallback, int max)
    {
        var value = input[key].Type == LuaValueType.Nil ? fallback : input[key].Read<string>();
        if (value.Length > max) throw new ArgumentException($"Card {key} is limited to {max} characters.");
        return value;
    }

    private static byte[] Bytes(LuaTable input, string key, byte[] fallback, int max) =>
        input[key].Type == LuaValueType.Nil ? fallback : HexBytes(input[key].Read<string>(), max);

    private static byte[] HexBytes(string value, int max)
    {
        if (value.Length > max * 2) throw new ArgumentException($"Card byte buffer is limited to {max} bytes.");
        return Convert.FromHexString(value);
    }
}
