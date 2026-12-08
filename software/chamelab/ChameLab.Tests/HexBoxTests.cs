using Avalonia;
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

    [Fact]
    public void FixedLengthProvidesUnderscorePlaceholderOnlyForSingleLength()
    {
        var fixedBox = new HexBox { ByteLengths = "4", FixedLength = true, Text = "" };
        Assert.Equal("__ __ __ __", fixedBox.FixedPlaceholderFor(""));
        Assert.Equal("A1 B_ __ __", fixedBox.FixedPlaceholderFor("A1 B"));
        Assert.Null(fixedBox.FixedPlaceholderFor("A1 B2 C3 D4"));

        var multiBox = new HexBox { ByteLengths = "4,7,10", FixedLength = true, Text = "" };
        Assert.Null(multiBox.FixedPlaceholderFor(""));
    }

    [Fact]
    public void FixedLengthOverwritesWithoutShiftingSubsequentBytes()
    {
        var box = new HexBox { ByteLengths = "4", FixedLength = true, Text = "01 02" };
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 0;

        TypeText(box, "A");
        Assert.Equal("A1 02", box.Text);
        Assert.Equal(1, box.CaretIndex);
        box.ReleaseCaretHold();

        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 2;
        TypeText(box, "B");
        Assert.Equal("A1 B2", box.Text);
        Assert.Equal(4, box.CaretIndex);
        box.ReleaseCaretHold();

        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 5;
        TypeText(box, "CD");
        Assert.Equal("A1 B2 CD", box.Text);
        Assert.Equal(8, box.CaretIndex);
    }

    [Fact]
    public void FixedLengthBackspaceZeroesMiddleDigitsAndTrimsAtEnd()
    {
        var box = new HexBox { ByteLengths = "4", FixedLength = true, Text = "01 02 03 04" };
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 5; // "01 02| 03 04"

        PressKey(box, Key.Back);
        Assert.Equal("01 00 03 04", box.Text);
        Assert.Equal(4, box.CaretIndex);

        PressKey(box, Key.Back);
        Assert.Equal("01 00 03 04", box.Text);
        Assert.Equal(3, box.CaretIndex); // hopped over separator to start of byte 1

        PressKey(box, Key.Back);
        Assert.Equal("00 00 03 04", box.Text);
        Assert.Equal(1, box.CaretIndex);

        // From the end, Backspace removes trailing digits back toward empty.
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = box.Text!.Length;
        PressKey(box, Key.Back);
        Assert.Equal("00 00 03 0", box.Text);
        PressKey(box, Key.Back);
        Assert.Equal("00 00 03", box.Text);
        PressKey(box, Key.Back, KeyModifiers.Control);
        Assert.Equal("00 00", box.Text);
    }

    [Fact]
    public void FixedLengthDeleteZeroesMiddleDigitsAndClearsSelectionAtEnd()
    {
        var box = new HexBox { ByteLengths = "3", FixedLength = true, Text = "11 22 33" };
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = 2; // "11| 22 33"

        PressKey(box, Key.Delete);
        Assert.Equal("11 02 33", box.Text);
        Assert.Equal(4, box.CaretIndex);

        PressKey(box, Key.Delete);
        Assert.Equal("11 00 33", box.Text);
        Assert.Equal(6, box.CaretIndex);

        // Selecting all and deleting clears the box to empty.
        box.SelectionStart = 0;
        box.SelectionEnd = box.Text!.Length;
        PressKey(box, Key.Delete);
        Assert.Equal("", box.Text);
        Assert.Equal(0, box.CaretIndex);
    }

    [Fact]
    public void FixedLengthMiddleSelectionReplacementPreservesAlignment()
    {
        var box = new HexBox { ByteLengths = "4", FixedLength = true, Text = "01 02 03 04" };
        box.SelectionStart = 3;
        box.SelectionEnd = 5;

        TypeText(box, "A");
        Assert.Equal("01 A0 03 04", box.Text);
        Assert.Equal(4, box.CaretIndex);
    }

    [Fact]
    public void HalfWidthSpacesMeasureNarrowerThanFullSpaces()
    {
        var box = new HexBox();
        var half = box.TextWidth("00 00", halfSpaces: true);
        var full = box.TextWidth("00 00", halfSpaces: false);
        Assert.True(half < full, $"Expected half-space width ({half}) < full-space width ({full}).");
    }

    [Fact]
    public void UnboundedAndMultiLengthHexBoxKeepConstantWidthWhileTyping()
    {
        var unbounded = new HexBox { PlaceholderText = "Optional" };
        unbounded.Measure(new Size(double.PositiveInfinity, 100));
        var emptyWidth = unbounded.DesiredSize.Width;

        TypeText(unbounded, "01");
        unbounded.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(emptyWidth, unbounded.DesiredSize.Width, precision: 2);

        TypeText(unbounded, "0203040506070809101112");
        unbounded.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(emptyWidth, unbounded.DesiredSize.Width, precision: 2);

        var multi = new HexBox { ByteLengths = "4,7,10", PlaceholderText = "4/7/10 b" };
        multi.Measure(new Size(double.PositiveInfinity, 100));
        var multiEmpty = multi.DesiredSize.Width;

        TypeText(multi, "04");
        multi.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(multiEmpty, multi.DesiredSize.Width, precision: 2);

        TypeText(multi, "112233445566778899");
        multi.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(multiEmpty, multi.DesiredSize.Width, precision: 2);
    }

    [Fact]
    public void FixedLengthWidthDoesNotChangeOnHalfByteError()
    {
        var box = new HexBox { ByteLengths = "6", FixedLength = true, Text = "FF FF FF FF FF FF" };
        box.SelectionStart = box.SelectionEnd = box.CaretIndex = box.Text!.Length;
        box.Measure(new Size(double.PositiveInfinity, 100));
        var fullWidth = box.DesiredSize.Width;

        // Deleting one digit marks :invalid (half byte), but desired width must stay identical.
        PressKey(box, Key.Back);
        Assert.Contains(":invalid", box.Classes);
        box.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(fullWidth, box.DesiredSize.Width);

        box.Text = "";
        box.Measure(new Size(double.PositiveInfinity, 100));
        Assert.Equal(fullWidth, box.DesiredSize.Width);
    }

    [Fact]
    public void ByteCounterAlwaysShowsCurrentByteCountStartingAtZero()
    {
        var box = new HexBox { ByteLengths = "4,7,10", Text = "" };
        var chip = Assert.IsType<HexCountChip>(box.InnerRightContent);
        var counter = Assert.IsType<TextBlock>(chip.Child);
        Assert.Equal("0", counter.Text);

        TypeText(box, "0");
        Assert.Equal("1", counter.Text);

        TypeText(box, "4A1B2C3");
        Assert.Equal("4", counter.Text);
    }

    [Fact]
    public void WatermarkIsUprightAndLiftedOnlyWhenUnderscorePlaceholdersExist()
    {
        TextBlock? watermark = null;
        var template = new Avalonia.Controls.Templates.FuncControlTemplate<HexBox>((_, scope) =>
        {
            watermark = new TextBlock
            {
                Name = "PART_Placeholder",
                FontStyle = Avalonia.Media.FontStyle.Italic,
            };
            scope.Register("PART_Placeholder", watermark);
            var presenter = new Avalonia.Controls.Presenters.TextPresenter { Name = "PART_TextPresenter" };
            scope.Register("PART_TextPresenter", presenter);
            return new Panel { Children = { watermark, presenter } };
        });

        var box = new HexBox
        {
            Template = template,
            ByteLengths = "7",
            FixedLength = true,
            PlaceholderText = "Optional",
        };
        box.ApplyTemplate();

        Assert.NotNull(watermark);
        Assert.Equal(Avalonia.Media.FontStyle.Normal, watermark.FontStyle);
        Assert.True(watermark.Margin.Top < 0);
        Assert.Equal(-watermark.Margin.Top, watermark.Margin.Bottom);

        // Multi-length disables "_" placeholders, so watermark returns to normal baseline.
        box.ByteLengths = "4,7,10";
        Assert.Equal(default, watermark.Margin);
        Assert.Equal(Avalonia.Media.FontStyle.Normal, watermark.FontStyle);

        // Restoring a single fixed length brings "_" placeholders and the lift back.
        box.ByteLengths = "4";
        Assert.True(watermark.Margin.Top < 0);
    }
}
