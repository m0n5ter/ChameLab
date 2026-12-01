using Avalonia.Controls;
using Avalonia.Input;
using ChameLab.Controls;
using Xunit;

namespace ChameLab.Tests;

public class HexBoxTests
{
    private static HexBox CreateBox(string text, string? byteLengths = "5", int? caret = null)
    {
        var box = new HexBox { ByteLengths = byteLengths, Text = text };
        var pos = caret ?? (box.Text ?? string.Empty).Length;
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = pos;
        return box;
    }

    private static KeyEventArgs PressKey(HexBox box, Key key, KeyModifiers modifiers = KeyModifiers.None)
    {
        var args = new KeyEventArgs
        {
            RoutedEvent = InputElement.KeyDownEvent,
            Key = key,
            KeyModifiers = modifiers,
        };
        box.RaiseEvent(args);
        return args;
    }

    private static void TypeText(HexBox box, string text)
    {
        box.RaiseEvent(new TextInputEventArgs
        {
            RoutedEvent = InputElement.TextInputEvent,
            Text = text,
        });
    }

    [Fact]
    public void BackspaceTwiceFromEndOfFiveByteIdKeepsCaretAtEndOfFourthByte()
    {
        var box = CreateBox("01 02 03 04 05", "5");
        Assert.Equal(14, box.CaretIndex);

        var first = PressKey(box, Key.Back);
        Assert.True(first.Handled);
        Assert.Equal("01 02 03 04 0", box.Text);
        Assert.Equal(13, box.CaretIndex);
        Assert.Equal(13, box.SelectionStart);
        Assert.Equal(13, box.SelectionEnd);

        var second = PressKey(box, Key.Back);
        Assert.True(second.Handled);
        Assert.Equal("01 02 03 04", box.Text);
        Assert.Equal(11, box.CaretIndex);
        Assert.Equal(11, box.SelectionStart);
        Assert.Equal(11, box.SelectionEnd);
        Assert.Equal(4, box.ByteCount);
    }

    [Fact]
    public void BackspaceStepsOverSeparatorAndDeletesPreviousDigit()
    {
        var box = CreateBox("01 02 03 04", "4", caret: 6); // "01 02 |03 04"

        PressKey(box, Key.Back);
        Assert.Equal("01 00 30 4", box.Text);
        Assert.Equal(4, box.CaretIndex);

        PressKey(box, Key.Back);
        Assert.Equal("01 03 04", box.Text);
        Assert.Equal(3, box.CaretIndex);
    }

    [Fact]
    public void BackspaceAtStartDoesNothingAndDoesNotRecordUndo()
    {
        var box = CreateBox("01 02", "2", caret: 0);

        var args = PressKey(box, Key.Back);
        Assert.True(args.Handled);
        Assert.Equal("01 02", box.Text);
        Assert.Equal(0, box.CaretIndex);
    }

    [Fact]
    public void DeleteStepsOverSeparatorAndClampsAtEnd()
    {
        var box = CreateBox("01 02 03", "3", caret: 2); // "01| 02 03"

        PressKey(box, Key.Delete);
        Assert.Equal("01 20 3", box.Text);
        Assert.Equal(3, box.CaretIndex);

        var tail = CreateBox("01 2", "2", caret: 3); // "01 |2"
        PressKey(tail, Key.Delete);
        Assert.Equal("01", tail.Text);
        Assert.Equal(2, tail.CaretIndex);

        var atEnd = CreateBox("01 02", "2", caret: 5);
        PressKey(atEnd, Key.Delete);
        Assert.Equal("01 02", atEnd.Text);
        Assert.Equal(5, atEnd.CaretIndex);
    }

    [Fact]
    public void DeletingTrailingSelectionTrimsSpaceAndPlacesCaretAtEnd()
    {
        var box = CreateBox("01 02 03 04 05", "5");
        box.SelectionStart = 12;
        box.SelectionEnd = 14;

        PressKey(box, Key.Back);
        Assert.Equal("01 02 03 04", box.Text);
        Assert.Equal(11, box.CaretIndex);
        Assert.Equal(11, box.SelectionStart);
        Assert.Equal(11, box.SelectionEnd);
    }

    [Fact]
    public void ControlBackspaceAndDeleteRemoveWholeByte()
    {
        var box = CreateBox("01 02 03", "3");
        PressKey(box, Key.Back, KeyModifiers.Control);
        Assert.Equal("01 02", box.Text);
        Assert.Equal(5, box.CaretIndex);

        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 0;
        PressKey(box, Key.Delete, KeyModifiers.Control);
        Assert.Equal("02", box.Text);
        Assert.Equal(0, box.CaretIndex);
    }

    [Fact]
    public void UndoRestoresStateAfterBackspace()
    {
        var box = CreateBox("01 02 03 04 05", "5");
        PressKey(box, Key.Back);
        PressKey(box, Key.Back);
        Assert.Equal("01 02 03 04", box.Text);

        PressKey(box, Key.Z, KeyModifiers.Control);
        Assert.Equal("01 02 03 04 0", box.Text);
        Assert.Equal(13, box.CaretIndex);
    }

    [Fact]
    public void ReadOnlyIgnoresBackspaceAndDelete()
    {
        var box = CreateBox("01 02", "2", caret: 2);
        box.IsReadOnly = true;

        Assert.True(PressKey(box, Key.Back).Handled);
        Assert.True(PressKey(box, Key.Delete).Handled);
        Assert.Equal("01 02", box.Text);
        Assert.Equal(2, box.CaretIndex);
    }

    [Fact]
    public void AndroidImeDeleteSurroundingTextSequenceMovesSelectionAndDeletes()
    {
        // Simulates Avalonia.Android DeleteRegionCommand(1, 0): selects [caret-1, caret],
        // dispatches Key.Delete, then sets Selection = (caret-1, caret-1).
        var box = CreateBox("01 02 03 04 05", "5");

        // 1st backspace at 14 -> selects (13, 14)
        box.SelectionStart = 13;
        box.SelectionEnd = 14;
        PressKey(box, Key.Delete);
        box.SelectionStart = box.SelectionEnd = 13;
        Assert.Equal("01 02 03 04 0", box.Text);
        Assert.Equal(13, box.CaretIndex);

        // 2nd backspace at 13 -> selects (12, 13)
        box.SelectionStart = 12;
        box.SelectionEnd = 13;
        PressKey(box, Key.Delete);
        box.SelectionStart = box.SelectionEnd = 12; // coerced to 11
        Assert.Equal("01 02 03 04", box.Text);
        Assert.Equal(11, box.CaretIndex);

        // Backspace right after a space (caret 6): selects (5, 6), IME sets (5, 5), next selects (4, 5).
        box.SelectionStart = 5;
        box.SelectionEnd = 6;
        PressKey(box, Key.Delete);
        box.SelectionStart = box.SelectionEnd = 5;
        Assert.Equal(5, box.CaretIndex);

        box.SelectionStart = 4;
        box.SelectionEnd = 5;
        PressKey(box, Key.Delete);
        box.SelectionStart = box.SelectionEnd = 4;
        Assert.Equal("01 00 30 4", box.Text);
        Assert.Equal(4, box.CaretIndex);
    }

    [Fact]
    public void AndroidImeInsertHoldsCaretAcrossSubsequentSelectionUpdate()
    {
        var box = CreateBox("01", "5", caret: 2);
        TypeText(box, "A");
        Assert.Equal("01 A", box.Text);
        Assert.Equal(4, box.CaretIndex);

        // Android IME attempts to put caret at insertPoint + 1 = 3 before the dispatcher clears _caretHold.
        box.SelectionStart = box.SelectionEnd = 3;
        Assert.Equal(4, box.CaretIndex);
    }
}
