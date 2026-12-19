using System;
using System.Buffers.Binary;
using ChameLab.Models;
using Xunit;

namespace ChameLab.Tests;

public class StorageBudgetCalculatorTests
{
    [Fact]
    public void CountsOldAndNewRecordsDuringAtomicReplacement()
    {
        var stats = Stats(163864, 0);
        var budget = StorageBudgetCalculator.Calculate(stats, [8000], replacedBytes: 12000);
        Assert.Equal(StorageFit.Insufficient, budget.Fit);
        Assert.Equal(11988, budget.ProjectedFreeBytes);
        Assert.Equal(-12, budget.PeakFreeBytes);
    }

    [Fact]
    public void FragmentedFreeSpaceIsUncertain()
    {
        var stats = Stats(10000, 2000);
        var budget = StorageBudgetCalculator.Calculate(stats, [4100, 4100], 0);
        Assert.Equal(StorageFit.Uncertain, budget.Fit);
    }

    [Fact]
    public void SmallWritesFitOneAvailableContiguousRegion()
    {
        var budget = StorageBudgetCalculator.Calculate(Stats(0, 0), [30, 46], 0);
        Assert.Equal(StorageFit.Fits, budget.Fit);
        Assert.Equal(104, budget.NewRecordBytes);
    }

    [Fact]
    public void OversizedRecordFailsDespiteAggregateFreeSpace() =>
        Assert.Equal(StorageFit.Insufficient, StorageBudgetCalculator.Calculate(Stats(0, 0), [8173], 0).Fit);

    private static DeviceStorageStats Stats(uint used, uint dirty)
    {
        var data = new byte[DeviceStorageStats.WireSize];
        uint[] values = [171864, 8184, used, dirty, 171864 - used + dirty, Math.Min(8184u, 171864 - used)];
        for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 4), values[i]);
        return DeviceStorageStats.Decode(data);
    }
}
