using System;
using System.Collections.Generic;

namespace ChameLab.Models;

public enum StorageFit { Fits, Uncertain, Insufficient }

/// <summary>Space required while all new records and the previous committed records coexist.</summary>
public sealed record StorageBudget(
    StorageFit Fit, long NewRecordBytes, long ProjectedFreeBytes, long PeakFreeBytes);

public static class StorageBudgetCalculator
{
    public const int RecordHeaderBytes = 12;

    public static int RecordFlashBytes(int payloadBytes)
    {
        if (payloadBytes <= 0) throw new ArgumentOutOfRangeException(nameof(payloadBytes));
        return checked(RecordHeaderBytes + ((payloadBytes + 3) & ~3));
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
