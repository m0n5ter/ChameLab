using System;
using System.Collections.Generic;
using System.Linq;

namespace ChameLab.Models;

public enum StorageFit { Fits, Uncertain, Insufficient }

/// <summary>Space required while all new records and the previous committed records coexist.</summary>
public sealed record StorageBudget(
    StorageFit Fit, long NewRecordBytes, long ProjectedFreeBytes, long PeakFreeBytes);

public sealed record ProfilePageBudget(IReadOnlyList<int> PayloadSizes, long ReplacedBytes);

public static class StorageBudgetCalculator
{
    public const int RecordHeaderBytes = 12;

    public static int RecordFlashBytes(int payloadBytes)
    {
        if (payloadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(payloadBytes));
        return checked(RecordHeaderBytes + ((payloadBytes + 3) & ~3));
    }

    /// <summary>Unchanged immutable pages are reused by the firmware during a list save.</summary>
    public static ProfilePageBudget ProfilePages(IReadOnlyList<byte[]> previous, IReadOnlyList<byte[]> pending, bool hadRoot)
    {
        const int pageCards = StoredCardLists.PageCards;
        var oldPages = hadRoot ? (previous.Count + pageCards - 1) / pageCards : 0;
        var newPages = (pending.Count + pageCards - 1) / pageCards;
        var sizes = new List<int> { StoredCardLists.RootHeaderBytes + newPages * 2 };
        long replaced = hadRoot ? RecordFlashBytes(StoredCardLists.RootHeaderBytes + oldPages * 2) : 0;
        for (var page = 0; page < Math.Max(oldPages, newPages); page++)
        {
            var oldEntries = page < oldPages ? previous.Skip(page * pageCards).Take(pageCards).ToArray() : [];
            var newEntries = page < newPages ? pending.Skip(page * pageCards).Take(pageCards).ToArray() : [];
            var equal = oldEntries.Length == newEntries.Length;
            for (var i = 0; equal && i < newEntries.Length; i++) equal = oldEntries[i].AsSpan().SequenceEqual(newEntries[i]);
            if (equal) continue;
            if (newEntries.Length > 0) sizes.Add(newEntries.Sum(entry => entry.Length));
            if (oldEntries.Length > 0) replaced += RecordFlashBytes(oldEntries.Sum(entry => entry.Length));
        }
        return new ProfilePageBudget(sizes, replaced);
    }

    /// <param name="newPayloadSizes">All staged records and commit metadata, in write order.</param>
    /// <param name="replacedBytes">Existing live record bytes reclaimed only after the commit succeeds.</param>
    /// <param name="reserveBytes">Optional conservative headroom. Exhausting it makes the result uncertain.</param>
    public static StorageBudget Calculate(DeviceStorageStats stats, IReadOnlyList<int> newPayloadSizes,
        long replacedBytes, int reserveBytes = 0)
    {
        ArgumentNullException.ThrowIfNull(stats);
        ArgumentNullException.ThrowIfNull(newPayloadSizes);
        if (replacedBytes < 0 || replacedBytes > stats.LiveBytes) throw new ArgumentOutOfRangeException(nameof(replacedBytes));
        if (reserveBytes < 0) throw new ArgumentOutOfRangeException(nameof(reserveBytes));

        long required = 0;
        var recordsValid = true;
        foreach (var size in newPayloadSizes)
        {
            var bytes = RecordFlashBytes(size);
            recordsValid &= bytes <= stats.PageUsableBytes;
            required = checked(required + bytes);
        }
        var peakFree = stats.FreeAfterGcBytes - required;
        var projectedFree = peakFree + replacedBytes;
        var fit = !recordsValid || peakFree < 0 ? StorageFit.Insufficient :
            required <= stats.LargestContiguousBytes && stats.ReservedBytes == 0 && peakFree >= reserveBytes
                ? StorageFit.Fits : StorageFit.Uncertain;
        return new StorageBudget(fit, required, projectedFree, peakFree);
    }
}
