using System;
using System.Buffers.Binary;
using ChameLab.Protocol;

namespace ChameLab.Models;

/// <summary>A live device snapshot. Slot revisions are RAM-only invalidation counters, not flash versions.</summary>
public sealed record DeviceState(int ActiveSlot, DeviceMode Mode, bool FieldActive, BatteryInfo Battery,
    byte ChangedSlots, uint[]? SlotRevisions)
{
    public static DeviceState Decode(ReadOnlySpan<byte> data)
    {
        if ((data.Length != 9 && data.Length != 41) || data[0] != 1 || data[1] >= 8
            || data[2] > 1 || data[3] > 1 || data[7] > 100 || data[8] > (byte)BatteryCondition.Excellent)
            throw new FormatException("Invalid device state snapshot.");
        uint[]? revisions = null;
        if (data.Length == 41)
        {
            revisions = new uint[8];
            for (var i = 0; i < 8; i++) revisions[i] = BinaryPrimitives.ReadUInt32BigEndian(data[(9 + i * 4)..]);
        }
        return new DeviceState(data[1] + 1, data[2] == 1 ? DeviceMode.Reader : DeviceMode.Tag, data[3] != 0,
            new BatteryInfo(BinaryPrimitives.ReadUInt16BigEndian(data[5..]), data[7], (BatteryCondition)data[8]),
            data[4], revisions);
    }
}
