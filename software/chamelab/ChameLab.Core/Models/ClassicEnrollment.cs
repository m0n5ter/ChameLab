using System;
using System.Collections.Generic;
using System.Linq;
using ChameLab.Protocol;
using ChameLab.Services;

namespace ChameLab.Models;

/// <summary>One recovered MIFARE Classic key candidate at a specific sector and key slot.</summary>
public sealed record ClassicEnrollmentKeyEntry(int Sector, MfKeyType KeyType, byte[] Key)
{
    public string KeyHex => Convert.ToHexString(Key);
    public string PositionLabel => $"S{Sector:D2} {(KeyType == MfKeyType.A ? 'A' : 'B')}";
}

/// <summary>All candidate keys recovered for a single (sector, key type) position.</summary>
public sealed record ClassicEnrollmentKeyAxis(int Sector, MfKeyType KeyType, IReadOnlyList<byte[]> Keys);

/// <summary>One combination assigning one candidate key to every captured (sector, key type) position.</summary>
public sealed class ClassicEnrollmentCombination
{
    public ClassicEnrollmentCombination(IReadOnlyList<ClassicEnrollmentKeyEntry> entries)
    {
        Entries = entries;
        Summary = string.Join(", ", entries.Select(e =>
            $"S{e.Sector}{(e.KeyType == MfKeyType.A ? 'A' : 'B')}: {e.KeyHex}"));
    }

    public IReadOnlyList<ClassicEnrollmentKeyEntry> Entries { get; }
    public string Summary { get; }
}

/// <summary>
/// Pure-logic helpers for ClassicEnrollment intercom key enrollment: preparing the blank MFC 1K slot image
/// (with UID copied into block 1), enumerating recovered-key combinations, and applying the confirmed keys.
/// </summary>
public static class ClassicEnrollmentEnrollment
{
    public const int MaxCombinations = 256;
    private static readonly byte[] DefaultAtqa = [0x04, 0x00];
    private const byte DefaultSak = 0x08;

    /// <summary>
    /// Creates a blank MIFARE Classic 1K card with the specified UID/ATQA/SAK and writes a copy
    /// of the UID to the start of block 1 as required by ClassicEnrollment readers.
    /// </summary>
    public static CardSave CreateSlotBlankCard(byte[] uid, byte? sak = null, byte[]? atqa = null,
        string name = "", string folder = "", string? color = null)
    {
        ArgumentNullException.ThrowIfNull(uid);
        var actualAtqa = atqa is { Length: 2 } ? (byte[])atqa.Clone() : (byte[])DefaultAtqa.Clone();
        var actualSak = sak ?? DefaultSak;
        var blocks = BlankMemory.Create(TagSpecificType.Mifare1024, uid, actualSak, actualAtqa);
        CopyUidToBlock1(blocks, uid);

        return new CardSave
        {
            Name = name,
            Folder = folder,
            Color = color ?? string.Empty,
            Tag = TagSpecificType.Mifare1024,
            Uid = (byte[])uid.Clone(),
            Sak = actualSak,
            Atqa = actualAtqa,
            Data = blocks,
        };
    }

    /// <summary>Copies the UID bytes to offset 0 of block 1 while preserving remaining bytes.</summary>
    public static void CopyUidToBlock1(IList<byte[]> blocks, ReadOnlySpan<byte> uid)
    {
        if (blocks.Count < 2 || blocks[1].Length < 16)
            return;
        var len = Math.Min(uid.Length, 16);
        uid[..len].CopyTo(blocks[1]);
    }

    /// <summary>
    /// Groups recovered keys by (Sector, KeyType), deduplicates per position, and orders deterministically.
    /// </summary>
    public static IReadOnlyList<ClassicEnrollmentKeyAxis> BuildAxes(IEnumerable<ClassicEnrollmentKeyEntry> recoveredKeys)
    {
        ArgumentNullException.ThrowIfNull(recoveredKeys);
        return recoveredKeys
            .Where(k => k.Sector is >= 0 and < 16 && k.Key.Length == 6)
            .GroupBy(k => (k.Sector, k.KeyType))
            .OrderBy(g => g.Key.Sector)
            .ThenBy(g => g.Key.KeyType)
            .Select(g =>
            {
                var distinct = g
                    .Select(x => (byte[])x.Key.Clone())
                    .DistinctBy(Convert.ToHexString)
                    .OrderBy(Convert.ToHexString, StringComparer.Ordinal)
                    .ToArray();
                return new ClassicEnrollmentKeyAxis(g.Key.Sector, g.Key.KeyType, distinct);
            })
            .Where(a => a.Keys.Count > 0)
            .ToArray();
    }

    /// <summary>Computes the Cartesian product count, capped at <paramref name="maxCombinations"/>.</summary>
    public static int CountCombinations(IReadOnlyList<ClassicEnrollmentKeyAxis> axes, int maxCombinations = MaxCombinations)
    {
        if (axes.Count == 0 || maxCombinations <= 0) return 0;
        long total = 1;
        foreach (var axis in axes)
        {
            if (axis.Keys.Count == 0) return 0;
            total *= axis.Keys.Count;
            if (total >= maxCombinations) return maxCombinations;
        }
        return (int)total;
    }

    /// <summary>Builds the Cartesian product of candidate keys across all axes.</summary>
    public static IReadOnlyList<ClassicEnrollmentCombination> BuildCombinations(
        IReadOnlyList<ClassicEnrollmentKeyAxis> axes, int maxCombinations = MaxCombinations)
    {
        if (axes.Count == 0 || maxCombinations <= 0) return [];
        foreach (var axis in axes)
            if (axis.Keys.Count == 0) return [];

        var result = new List<ClassicEnrollmentCombination>();
        var current = new ClassicEnrollmentKeyEntry[axes.Count];

        void Recurse(int depth)
        {
            if (result.Count >= maxCombinations) return;
            if (depth == axes.Count)
            {
                result.Add(new ClassicEnrollmentCombination(current.ToArray()));
                return;
            }
            var axis = axes[depth];
            foreach (var key in axis.Keys)
            {
                current[depth] = new ClassicEnrollmentKeyEntry(axis.Sector, axis.KeyType, key);
                Recurse(depth + 1);
                if (result.Count >= maxCombinations) return;
            }
        }

        Recurse(0);
        return result;
    }

    /// <summary>
    /// Produces the 16-byte sector trailer updates needed to emulate <paramref name="combination"/>
    /// inside a blank MIFARE Classic 1K slot without altering block 0 or block 1.
    /// </summary>
    public static IReadOnlyList<(int Block, byte[] Data)> BuildSlotTrailers(
        ClassicEnrollmentCombination combination, IReadOnlyList<byte[]>? baseData = null)
    {
        ArgumentNullException.ThrowIfNull(combination);
        var result = new List<(int Block, byte[] Data)>();
        foreach (var bySector in combination.Entries.GroupBy(e => e.Sector).OrderBy(g => g.Key))
        {
            var block = MifareClassic.SectorFirstBlock(bySector.Key) + MifareClassic.BlocksInSector(bySector.Key) - 1;
            var trailer = baseData is not null && block < baseData.Count && baseData[block].Length == 16
                ? (byte[])baseData[block].Clone()
                : MifareClassic.BlankBlock(block);
            foreach (var entry in bySector)
            {
                var offset = entry.KeyType == MfKeyType.A ? 0 : 10;
                entry.Key.AsSpan(0, 6).CopyTo(trailer.AsSpan(offset));
            }
            result.Add((block, trailer));
        }
        return result;
    }

    /// <summary>
    /// Ensures 64 MFC 1K blocks on <paramref name="target"/>, copies its UID to the start of block 1,
    /// writes the confirmed sector keys into the sector trailers, clears unknown-key flags for those slots,
    /// and returns the corresponding <see cref="KnownMifareKey"/> records for known-keys persistence.
    /// </summary>
    public static IReadOnlyList<KnownMifareKey> ApplyWinningKeysToCard(
        CardSave target, IReadOnlyList<ClassicEnrollmentKeyEntry> winningKeys)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(winningKeys);

        if (target.Tag != TagSpecificType.Mifare1024)
            target.Tag = TagSpecificType.Mifare1024;
        if (target.Atqa.Length != 2) target.Atqa = (byte[])DefaultAtqa.Clone();
        if (target.Sak == 0) target.Sak = DefaultSak;

        if (target.Data.Count != 64 || target.Data.Any(b => b.Length != 16))
        {
            var blank = BlankMemory.Create(TagSpecificType.Mifare1024, target.Uid, target.Sak, target.Atqa);
            for (var b = 0; b < Math.Min(target.Data.Count, blank.Count); b++)
                if (target.Data[b].Length == 16) blank[b] = (byte[])target.Data[b].Clone();
            target.Data = blank;
        }
        else
        {
            // Keep own cloned arrays so saving/editing doesn't alias caller buffers.
            target.Data = target.Data.Select(b => (byte[])b.Clone()).ToList();
        }

        CopyUidToBlock1(target.Data, target.Uid);

        var known = new List<KnownMifareKey>();
        foreach (var entry in winningKeys)
        {
            if (entry.Sector is < 0 or >= 16 || entry.Key.Length != 6) continue;
            var trailerBlock = MifareClassic.SectorFirstBlock(entry.Sector) + MifareClassic.BlocksInSector(entry.Sector) - 1;
            var offset = entry.KeyType == MfKeyType.A ? 0 : 10;
            entry.Key.AsSpan(0, 6).CopyTo(target.Data[trailerBlock].AsSpan(offset));

            if (entry.KeyType == MfKeyType.A) target.Extra.UnknownKeyA.Remove(entry.Sector);
            else target.Extra.UnknownKeyB.Remove(entry.Sector);

            known.Add(new KnownMifareKey(entry.Sector, entry.KeyType, (byte[])entry.Key.Clone()));
        }

        return known;
    }
}
