using System;
using System.Linq;
using ChameLab.Controls;
using Xunit;

namespace ChameLab.Tests;

public class HexBufferSliceTests
{
    [Fact]
    public void SliceEditsOriginalRowsAndSharesUndoAcrossSectors()
    {
        var rows = Enumerable.Range(0, 12).Select(_ => Array.Empty<byte>()).ToList();
        var memory = new HexBuffer(rows, 16);
        var first = memory.Slice(4, 4);
        var second = memory.Slice(8, 4);
        var changes = 0;
        first.Changed += (_, _) => changes++;
        Assert.False(first.IsRead(0));
        first.Write(0, [0xAB]);
        second.Write(0, [0xCD]);
        Assert.Equal(0xAB, rows[4][0]);
        Assert.Equal(0xCD, rows[8][0]);
        Assert.True(first.IsChanged(0));
        Assert.True(second.Undo());
        Assert.Empty(rows[8]);
        Assert.True(first.Undo());
        Assert.Empty(rows[4]);
        Assert.True(second.Redo());
        Assert.Equal(0xAB, rows[4][0]);
        Assert.Equal(5, changes);
    }

    [Fact]
    public void SliceClipsPasteAndRetainsAbsoluteLabelsAndByteMeaning()
    {
        var rows = Enumerable.Range(0, 20).Select(_ => new byte[16]).ToList();
        var memory = new HexBuffer(rows, 16)
        {
            RowLabel = row => row.ToString("D3"),
            Classify = (row, _) => row == 15 ? HexCellKind.KeyA : HexCellKind.Data,
            GroupHeader = row => ($"Sector {row / 4}", null),
            Describe = (row, col) => $"{row}:{col}",
        };
        var sector = memory.Slice(12, 4);
        Assert.Equal(192, sector.ByteOffset);
        Assert.Equal("012", sector.RowLabel(0));
        Assert.Equal("Sector 3", sector.GroupHeader(0)!.Value.Title);
        Assert.Equal(HexCellKind.KeyA, sector.Classify(3, 0));
        Assert.Equal("15:10", sector.Describe(3, 10));
        Assert.Equal(1, sector.Write(63, [1, 2, 3]));
        Assert.Equal(1, rows[15][15]);
        Assert.Equal(0, rows[16][0]);
        Assert.Equal(0, sector.Write(64, [1]));
        Assert.False(sector.CanResize);
    }

    [Fact]
    public void SliceKeepsRowsPerLine()
    {
        var rows = Enumerable.Range(0, 45).Select(_ => new byte[4]).ToList();
        var memory = new HexBuffer(rows, 4) { RowsPerLine = 4 };
        Assert.Equal(4, memory.Slice(4, 8).RowsPerLine);
    }

    [Fact]
    public void TrackedBufferMarksOnlyWrittenBytesInsideUnreadRowsAcrossSlicesAndUndo()
    {
        var readRow = Enumerable.Range(0, 16).Select(i => (byte)(0x10 + i)).ToArray();
        var memory = new HexBuffer([readRow, []], 16) { TrackEditedOffsets = true };
        var blk0 = memory.Slice(0, 1);
        var blk1 = memory.Slice(1, 1);

        Assert.True(blk1.TrackEditedOffsets);
        Assert.False(blk1.IsRead(0));

        // Simulate typing 0x1E=00 and 0x1F=07 in an initially unread block without clobbering 0..13.
        blk1.Write(14, [0x00]);
        blk1.Write(15, [0x07]);

        Assert.True(blk1.IsRead(0));
        for (var col = 0; col < 14; col++)
        {
            Assert.False(blk1.IsEdited(col));
            Assert.False(blk1.IsByteModified(col));
            Assert.False(memory.IsEdited(16 + col));
        }
        Assert.True(blk1.IsEdited(14));
        Assert.True(blk1.IsByteModified(14));
        Assert.True(blk1.IsEdited(15));
        Assert.True(blk1.IsByteModified(15));
        Assert.True(memory.IsEdited(16 + 14));
        Assert.True(memory.IsEdited(16 + 15));

        Assert.True(blk1.Undo());
        Assert.True(blk1.IsEdited(14));
        Assert.False(blk1.IsEdited(15));

        Assert.True(blk1.Undo());
        Assert.False(blk1.IsRead(0));
        Assert.False(blk1.IsEdited(14));

        Assert.True(blk1.Redo());
        Assert.True(blk1.IsEdited(14));
        Assert.False(blk1.IsEdited(15));

        // On an originally read row, reverting to the original byte clears IsEdited.
        blk0.Write(0, [0x99]);
        Assert.True(blk0.IsEdited(0));
        blk0.Write(0, [0x10]);
        Assert.False(blk0.IsEdited(0));
    }
}
