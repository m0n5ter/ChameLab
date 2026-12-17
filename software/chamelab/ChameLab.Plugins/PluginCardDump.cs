using ChameLab.Models;
using Lua;

namespace ChameLab.Plugins;

internal static class PluginCardDump
{
    public static LuaTable ToTable(CardSave card, int? pageCount = null, bool allowComplete = true)
    {
        if (card.Data.Count > 4096 || card.Data.Sum(row => (long)row.Length) > 4096)
            throw new InvalidOperationException("Plugin card dumps are limited to 4096 rows and 4096 bytes.");

        var classicBlocks = card.Tag.MifareClassicBlocks();
        var expectedCount = classicBlocks > 0 ? classicBlocks : pageCount ?? card.Tag.UltralightPages();
        var blockSize = classicBlocks > 0 ? 16 : 4;
        var blockCount = Math.Max(expectedCount, card.Data.Count);
        var complete = allowComplete && expectedCount > 0 && card.Data.Count == expectedCount;
        var blocks = new LuaTable();
        var readCount = 0;
        for (var index = 0; index < blockCount; index++)
        {
            var data = index < card.Data.Count ? card.Data[index] : [];
            var row = new LuaTable { ["block"] = index, ["read"] = data.Length > 0 };
            if (data.Length > 0)
            {
                row["hex"] = Convert.ToHexString(data);
                readCount++;
            }
            complete &= data.Length == blockSize;
            blocks[index + 1] = row;
        }

        var result = new LuaTable
        {
            ["id"] = card.Id, ["tag"] = card.Tag.ToString(), ["uid"] = Convert.ToHexString(card.Uid),
            ["name"] = card.Name, ["folder"] = card.Folder, ["color"] = card.Color,
            ["sak"] = card.Sak.ToString("X2"), ["atqa"] = Convert.ToHexString(card.Atqa),
            ["ats"] = Convert.ToHexString(card.Ats), ["blocks"] = blocks,
            ["block_count"] = blockCount, ["blocks_read"] = readCount, ["complete"] = complete,
        };
        if (complete) result["dump_hex"] = Convert.ToHexString(card.Data.SelectMany(row => row).ToArray());
        if (card.Extra.UltralightVersion.Length > 0)
            result["version"] = Convert.ToHexString(card.Extra.UltralightVersion);
        if (card.Extra.UltralightSignature.Length > 0)
            result["signature"] = Convert.ToHexString(card.Extra.UltralightSignature);
        AddNumbers(result, "counters", card.Extra.UltralightCounters);
        AddNumbers(result, "unknown_key_a", card.Extra.UnknownKeyA);
        AddNumbers(result, "unknown_key_b", card.Extra.UnknownKeyB);
        return result;
    }

    private static void AddNumbers(LuaTable result, string field, List<int> values)
    {
        if (values.Count == 0) return;
        var items = new LuaTable();
        for (var i = 0; i < values.Count; i++) items[i + 1] = values[i];
        result[field] = items;
    }
}
