using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace ChameLab.Models;

/// <summary>A snapshot of FDS usage, including reclaimable space and reservations.</summary>
public sealed class DeviceStorageStats
{
    public const int SlotCount = 8;
    public const int WireSize = (7 + 2 * SlotCount) * sizeof(uint);

    public uint TotalBytes { get; private init; }
    public uint PageUsableBytes { get; private init; }
    public uint UsedBytes { get; private init; }
    public uint DirtyBytes { get; private init; }
    public uint FreeAfterGcBytes { get; private init; }
    public uint LargestContiguousBytes { get; private init; }
    public uint ReservedBytes { get; private init; }
    public IReadOnlyList<uint> SlotHfBytes { get; private init; } = [];
    public IReadOnlyList<uint> SlotLfBytes { get; private init; } = [];

    public uint FreeNowBytes => TotalBytes - UsedBytes;
    public uint UsedAfterGcBytes => TotalBytes - FreeAfterGcBytes;
    public uint LiveBytes => UsedBytes - DirtyBytes - ReservedBytes;
    public double LiveKiB => LiveBytes / 1024d;
    public double UsedKiB => UsedBytes / 1024d;
    public double UsedAfterGcKiB => UsedAfterGcBytes / 1024d;
    public double TotalKiB => TotalBytes / 1024d;
    public double FreeAfterGcKiB => FreeAfterGcBytes / 1024d;
    public int FreeAfterGcPercent => TotalBytes == 0 ? 0
        : (int)Math.Round(100d * FreeAfterGcBytes / TotalBytes, MidpointRounding.AwayFromZero);
    public int UsedAfterGcPercent => TotalBytes == 0 ? 0
        : Math.Clamp((int)Math.Round(100d * UsedAfterGcBytes / TotalBytes, MidpointRounding.AwayFromZero), 0, 100);
    public double LivePercent => TotalBytes == 0 ? 0 : 100d * LiveBytes / TotalBytes;
    public double UsedPercent => TotalBytes == 0 ? 0 : 100d * UsedBytes / TotalBytes;

    public static DeviceStorageStats Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length != WireSize)
            throw new InvalidDataException("Invalid storage statistics response length.");

        Span<uint> values = stackalloc uint[WireSize / sizeof(uint)];
        for (var i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadUInt32BigEndian(data[(i * sizeof(uint))..]);

        var total = values[0];
        var page = values[1];
        var used = values[2];
        var dirty = values[3];
        var reserved = values[^1];
        if (page < 12 || total < page || total % page != 0 ||
            used > total || dirty > used || reserved > used - dirty ||
            values[4] != total - used + dirty || values[5] > page || values[5] > total - used)
            throw new InvalidDataException("Inconsistent storage statistics response.");

        ulong slotBytes = 0;
        for (var i = 0; i < 2 * SlotCount; i++)
            slotBytes += values[6 + i];
        if (slotBytes > used - dirty - reserved)
            throw new InvalidDataException("Slot storage exceeds the live FDS record size.");

        return new DeviceStorageStats
        {
            TotalBytes = total,
            PageUsableBytes = page,
            UsedBytes = used,
            DirtyBytes = dirty,
            FreeAfterGcBytes = values[4],
            LargestContiguousBytes = values[5],
            SlotHfBytes = Array.AsReadOnly(values.Slice(6, SlotCount).ToArray()),
            SlotLfBytes = Array.AsReadOnly(values.Slice(6 + SlotCount, SlotCount).ToArray()),
            ReservedBytes = reserved,
        };
    }
}
