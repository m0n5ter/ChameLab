using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services.Sqlite;

internal static class LibraryHelpers
{
    /// <summary>
    /// Folds text for case-insensitive substring matching across Latin, Cyrillic, and other Unicode scripts.
    /// Spaces are preserved unless stripped by the caller (e.g. hex search).
    /// </summary>
    public static string FoldForSearch(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.ToLowerInvariant();
    }

    public static string EscapeLike(string value)
    {
        if (value.IndexOfAny(['\\', '%', '_']) < 0) return value;
        var sb = new StringBuilder(value.Length + 4);
        foreach (var ch in value)
        {
            if (ch is '\\' or '%' or '_') sb.Append('\\');
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Extracts the 256-bit mask of all adjacent hex-char pairs in <paramref name="keys"/>.</summary>
    public static void AccumulateHexPairs(Span<ulong> mask4, IEnumerable<byte[]> keys)
    {
        foreach (var key in keys)
            AccumulateHexPairs(mask4, key);
    }

    public static void AccumulateHexPairs(Span<ulong> mask4, ReadOnlySpan<byte> key)
    {
        for (var i = 0; i < key.Length; i++)
        {
            var b = key[i];
            SetPairBit(mask4, b);
            if (i + 1 < key.Length)
            {
                var cross = ((b & 0x0F) << 4) | (key[i + 1] >> 4);
                SetPairBit(mask4, cross);
            }
        }
    }

    private static void SetPairBit(Span<ulong> mask4, int pair)
    {
        mask4[pair >> 6] |= 1UL << (pair & 63);
    }

    public static List<int> MaskToPairs(ReadOnlySpan<ulong> mask4)
    {
        var pairs = new List<int>();
        for (var word = 0; word < 4; word++)
        {
            var bits = mask4[word];
            while (bits != 0)
            {
                var tz = System.Numerics.BitOperations.TrailingZeroCount(bits);
                pairs.Add((word << 6) | tz);
                bits &= bits - 1;
            }
        }
        return pairs;
    }

    /// <summary>
    /// Parses a clean uppercase hex string of length >= 2 into its distinct adjacent byte pairs (0..255).
    /// </summary>
    public static int[] QueryHexPairs(string upperHex)
    {
        if (upperHex.Length < 2) return Array.Empty<int>();
        var set = new HashSet<int>();
        for (var i = 0; i + 1 < upperHex.Length; i++)
        {
            var hi = HexNibble(upperHex[i]);
            var lo = HexNibble(upperHex[i + 1]);
            if (hi < 0 || lo < 0) return Array.Empty<int>();
            set.Add((hi << 4) | lo);
        }
        return set.ToArray();
    }

    private static int HexNibble(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'A' and <= 'F' => c - 'A' + 10,
        >= 'a' and <= 'f' => c - 'a' + 10,
        _ => -1,
    };

    public static int PredominantKeyLength(Dictionary<int, (int Count, int FirstPos)> stats, int emptyLength)
    {
        if (stats.Count == 0) return emptyLength;
        var bestLen = emptyLength;
        var bestCount = -1;
        var bestPos = int.MaxValue;
        foreach (var (len, (count, firstPos)) in stats)
        {
            if (count > bestCount || (count == bestCount && firstPos < bestPos))
            {
                bestLen = len;
                bestCount = count;
                bestPos = firstPos;
            }
        }
        return bestLen;
    }

    public static CardBulkInsertRow ToCardRow(CardSave card, long? folderId, int position, long addedAt = 0)
    {
        var uidHex = Hex.Compact(card.Uid);
        var hasData = card.Data.Any(d => d.Length > 0) ? 1 : 0;
        var payloadJson = card.ToJson().ToJsonString();
        return new CardBulkInsertRow(
            Id: card.Id,
            FolderId: folderId,
            FolderPath: card.Folder,
            Position: position,
            Name: card.Name,
            NameFold: FoldForSearch(card.Name),
            Color: CardSave.NormalizeColor(card.Color),
            Uid: card.Uid,
            UidHex: uidHex,
            Tag: (int)card.Tag,
            SlotTag: (int)ChameleonClient.SlotTypeFor(card.Tag),
            Sense: (int)card.Sense,
            HasData: hasData,
            ContentHash: card.ContentHash(),
            PayloadJson: payloadJson,
            IdentityKeysHash: card.IdentityKeysHash(),
            AddedAt: addedAt);
    }

    public static string? CleanHexQuery(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;
        var clean = filter.Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        if (clean.Length < 2) return null;
        foreach (var c in clean)
            if (!Uri.IsHexDigit(c)) return null;
        return clean.ToUpperInvariant();
    }

    public static IReadOnlyList<int> MatchingTagValues(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return Array.Empty<int>();
        var list = new List<int>();
        foreach (var tag in Enum.GetValues<TagSpecificType>())
        {
            if (tag.DisplayName().Contains(filter, StringComparison.OrdinalIgnoreCase))
                list.Add((int)tag);
        }
        return list;
    }
}
