using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using Avalonia.Utilities;
using Avalonia.VisualTree;
using ChameLab.Localization;

namespace ChameLab.Controls;

/// <summary>
/// Text box for a short hex value (UID, SAK, ATQA...). Accepts only hex digits,
/// shows them upper-case in byte pairs with half-width spaces, overwrites once the
/// value is full and shows the byte count, flagged when the length isn't one
/// of <see cref="ByteLengths"/> (a longer value set from outside is kept, not cut). Pasting "04:a1-b2 c3" or "0x04A1" just works.
/// With <see cref="FixedLength"/> and a single byte length, unfilled nibbles display
/// as dimmed <c>_</c> placeholders and middle edits keep subsequent bytes aligned.
/// </summary>
[PseudoClasses(":invalid")]
public class HexBox : TextBox
{
    private static readonly string[] TemplatePartNames =
    [
        "PART_ScrollViewer",
        "PART_Placeholder",
        "PART_Watermark",
        "PART_FloatingPlaceholder",
    ];
    private const double SpaceScale = 0.5;
    private const int DefaultUnboundedBytes = 8;

    /// <summary>Allowed lengths in bytes, e.g. "4,7,10"; empty allows any length.</summary>
    public static readonly StyledProperty<string?> ByteLengthsProperty =
        AvaloniaProperty.Register<HexBox, string?>(nameof(ByteLengths));

    /// <summary>
    /// When true and <see cref="ByteLengths"/> specifies a single length, shows dimmed
    /// <c>_</c> placeholders for unfilled nibbles and keeps byte positions aligned on edits.
    /// </summary>
    public static readonly StyledProperty<bool> FixedLengthProperty =
        AvaloniaProperty.Register<HexBox, bool>(nameof(FixedLength));

    /// <summary>Marks the current value invalid even when its byte length matches <see cref="ByteLengths"/>.</summary>
    public static readonly StyledProperty<bool> IsInvalidProperty =
        AvaloniaProperty.Register<HexBox, bool>(nameof(IsInvalid));

    public static readonly DirectProperty<HexBox, int> ByteCountProperty =
        AvaloniaProperty.RegisterDirect<HexBox, int>(nameof(ByteCount), o => o.ByteCount);

    // Byte count chip; the UI font, not the box's mono one, keeps it narrow.
    private readonly TextBlock _counter = new()
    {
        FontFamily = FontFamily.Default,
        TextAlignment = TextAlignment.Center,
    };
    private readonly HexCountChip _counterChip;
    private readonly List<IDisposable> _presenterBindings = [];
    private HexTextPresenter? _presenter;
    private HexPlaceholderOverlay? _placeholderOverlay;
    private Control? _watermark;
    private int[] _lengths = [];
    private bool _normalizing;
    private int? _caretHold;
    private double _chromeWidth;
    private readonly List<(string Text, int Caret)> _undo = [];

    static HexBox()
    {
        TemplateProperty.OverrideMetadata<HexBox>(
            new StyledPropertyMetadata<IControlTemplate?>(coerce: CoerceTemplate));
    }

    private static IControlTemplate? CoerceTemplate(AvaloniaObject sender, IControlTemplate? value) =>
        value is null || value is HexBoxTemplate ? value : new HexBoxTemplate(value);

    public HexBox()
    {
        Classes.Add("hex");
        Classes.Add("mono");
        _counterChip = new HexCountChip { Child = _counter, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        InnerRightContent = _counterChip;
        TextInputOptions.SetShowSuggestions(this, false);
        TextInputOptions.SetAutoCapitalization(this, false);
        TextInputOptions.SetUppercase(this, true);
        ContextFlyout = CreateEditingFlyout();
        UpdateCounter();
        AddHandler(PastingFromClipboardEvent, OnPasting);
        AddHandler(CuttingToClipboardEvent, OnCutting);
    }

    protected override Type StyleKeyOverride => typeof(TextBox);

    public string? ByteLengths { get => GetValue(ByteLengthsProperty); set => SetValue(ByteLengthsProperty, value); }

    public bool FixedLength { get => GetValue(FixedLengthProperty); set => SetValue(FixedLengthProperty, value); }

    public bool IsInvalid { get => GetValue(IsInvalidProperty); set => SetValue(IsInvalidProperty, value); }

    public int ByteCount
    {
        get;
        private set => SetAndRaise(ByteCountProperty, ref field, value);
    }

    private int MaxBytes => _lengths.Length > 0 ? _lengths.Max() : 0;

    private bool IsFixedMode => FixedLength && _lengths.Length == 1;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _watermark = e.NameScope.Find<Control>("PART_Placeholder")
            ?? e.NameScope.Find<Control>("PART_Watermark");
        base.OnApplyTemplate(e);
        UpdateWatermark();
    }

    private HexTextPresenter? AttachPresenter(TextPresenter old)
    {
        foreach (var d in _presenterBindings) d.Dispose();
        _presenterBindings.Clear();

        var presenter = new HexTextPresenter(this)
        {
            Name = "PART_TextPresenter",
            Background = Brushes.Transparent,
        };
        var overlay = new HexPlaceholderOverlay(this, presenter)
        {
            IsHitTestVisible = false,
        };

        if (!ReplacePresenter(old.GetVisualParent(), old, overlay, presenter))
            return null;

        _presenter = presenter;
        _placeholderOverlay = overlay;
        BindPresenter(presenter, overlay);
        return presenter;
    }

    private static bool ReplacePresenter(Visual? parent, Control oldChild, Control overlay, Control presenter)
    {
        switch (parent)
        {
            case Panel panel:
            {
                var index = panel.Children.IndexOf(oldChild);
                if (index < 0) return false;
                panel.Children[index] = overlay;
                panel.Children.Insert(index + 1, presenter);
                return true;
            }
            case Decorator decorator when ReferenceEquals(decorator.Child, oldChild):
                decorator.Child = new Panel { Children = { overlay, presenter } };
                return true;
            case ContentControl content when ReferenceEquals(content.Content, oldChild):
                content.Content = new Panel { Children = { overlay, presenter } };
                return true;
            default:
                return false;
        }
    }

    private void BindPresenter(HexTextPresenter p, HexPlaceholderOverlay overlay)
    {
        void OneWay<T>(StyledProperty<T> target, AvaloniaProperty<T> source) =>
            _presenterBindings.Add(p.Bind(target, this.GetObservable(source)));

        OneWay(TextPresenter.TextProperty, TextProperty);
        // TextBox moves the presenter's caret while selecting, then updates its own
        // selection. Feeding that temporary caret back would collapse the selection.
        OneWay(TextPresenter.CaretIndexProperty, CaretIndexProperty);
        OneWay(TextPresenter.SelectionStartProperty, SelectionStartProperty);
        OneWay(TextPresenter.SelectionEndProperty, SelectionEndProperty);
        OneWay(TextElement.FontFamilyProperty, FontFamilyProperty);
        OneWay(TextElement.FontSizeProperty, FontSizeProperty);
        OneWay(TextElement.FontStyleProperty, FontStyleProperty);
        OneWay(TextElement.FontWeightProperty, FontWeightProperty);
        OneWay(TextElement.FontStretchProperty, FontStretchProperty);
        OneWay(TextElement.ForegroundProperty, ForegroundProperty);
        OneWay(TextPresenter.TextWrappingProperty, TextWrappingProperty);
        OneWay(TextPresenter.LineHeightProperty, LineHeightProperty);
        OneWay(TextPresenter.LetterSpacingProperty, LetterSpacingProperty);
        OneWay(TextPresenter.TextAlignmentProperty, TextAlignmentProperty);
        OneWay(TextPresenter.SelectionBrushProperty, SelectionBrushProperty);
        OneWay(TextPresenter.SelectionForegroundBrushProperty, SelectionForegroundBrushProperty);
        OneWay(TextPresenter.CaretBrushProperty, CaretBrushProperty);
        OneWay(TextPresenter.CaretBlinkIntervalProperty, CaretBlinkIntervalProperty);
        OneWay(TextPresenter.PasswordCharProperty, PasswordCharProperty);
        OneWay(TextPresenter.RevealPasswordProperty, RevealPasswordProperty);
        OneWay(HorizontalAlignmentProperty, HorizontalContentAlignmentProperty);
        OneWay(VerticalAlignmentProperty, VerticalContentAlignmentProperty);
        _presenterBindings.Add(overlay.Bind(VerticalAlignmentProperty, this.GetObservable(VerticalContentAlignmentProperty)));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        UpdateCounterMinWidth();
        var size = base.MeasureOverride(availableSize);
        if (MaxBytes > 0)
        {
            if (_presenter is not null) return size;
            var hasText = !string.IsNullOrEmpty(Text);
            var shownString = hasText ? Text : IsFixedMode ? null : PlaceholderText;
            var shown = TextWidth(shownString, halfSpaces: hasText);
            var full = Math.Ceiling(TextWidth(FullTemplateText(MaxBytes), halfSpaces: true)) + 1;
            var chrome = Math.Max(0, size.Width - shown);
            return new Size(Math.Min(Math.Max(size.Width, chrome + full), availableSize.Width), size.Height);
        }

        // Unbounded length: keep the natural width independent of the typed text so layouts
        // measuring at Infinity (FormColumns) or by content (FlowGrid) do not jump on every byte.
        var hasVal = !string.IsNullOrEmpty(Text);
        var shownUnbounded = TextWidth(hasVal ? Text : PlaceholderText, halfSpaces: hasVal);
        if (double.IsInfinity(availableSize.Width) || size.Width < availableSize.Width - 1)
            _chromeWidth = Math.Max(_chromeWidth, Math.Max(0, size.Width - shownUnbounded));

        var reference = Math.Max(
            TextWidth(PlaceholderText, halfSpaces: false),
            TextWidth(FullTemplateText(DefaultUnboundedBytes), halfSpaces: true));
        var unboundedChrome = Math.Max(_chromeWidth, Math.Max(0, size.Width - shownUnbounded));
        var targetWidth = Math.Min(unboundedChrome + reference, availableSize.Width);
        return new Size(targetWidth, size.Height);
    }

    private static bool HasFontManager()
    {
        if (Application.Current is null) return false;
        try { _ = FontManager.Current; return true; }
        catch { return false; }
    }

    internal double TextWidth(string? text, bool halfSpaces)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (!HasFontManager())
        {
            double units = 0;
            foreach (var ch in text) units += ch == ' ' && halfSpaces ? SpaceScale : 1.0;
            return units * FontSize * 0.6;
        }
        var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        if (!halfSpaces || !text.Contains(' '))
        {
            return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, FontSize, null).WidthIncludingTrailingWhitespace;
        }
        var overrides = BuildSpaceOverrides(text, typeface, FontSize, Foreground);
        using var layout = new TextLayout(
            text, typeface, FontSize, Foreground, TextAlignment.Left, TextWrapping.NoWrap,
            TextTrimming.None, null, FlowDirection.LeftToRight, double.PositiveInfinity,
            double.PositiveInfinity, LineHeight, LetterSpacing, 0, FontFeatures, overrides);
        return layout.WidthIncludingTrailingWhitespace;
    }

    private double CounterTextWidth(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        if (!HasFontManager())
            return text.Length * _counter.FontSize * 0.6;
        var typeface = new Typeface(_counter.FontFamily, _counter.FontStyle, _counter.FontWeight, _counter.FontStretch);
        return new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            typeface, _counter.FontSize, null).WidthIncludingTrailingWhitespace;
    }

    private void UpdateCounterMinWidth()
    {
        var maxDigit = 0.0;
        for (var d = '0'; d <= '9'; d++) maxDigit = Math.Max(maxDigit, CounterTextWidth(d.ToString()));
        var digits = MaxBytes is > 0 and < 10 ? 1 : 2;
        _counter.MinWidth = Math.Ceiling(digits * maxDigit);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ByteLengthsProperty || change.Property == FixedLengthProperty)
        {
            if (change.Property == ByteLengthsProperty)
            {
                _lengths = (ByteLengths ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => int.TryParse(s, out var n) ? n : 0).Where(n => n > 0).ToArray();
            }
            _chromeWidth = 0;
            UpdateWatermark();
            Normalize();
            _presenter?.RefreshLayout();
            _placeholderOverlay?.InvalidateMeasure();
            _placeholderOverlay?.InvalidateVisual();
            InvalidateMeasure();
        }
        else if (change.Property == TextProperty)
        {
            if (!_normalizing && !IsKeyboardFocusWithin) _undo.Clear();
            Normalize();
            _placeholderOverlay?.InvalidateMeasure();
            _placeholderOverlay?.InvalidateVisual();
        }
        else if (change.Property == IsInvalidProperty)
        {
            UpdateCounter(CurrentDigitCount());
        }
        else if (change.Property == PlaceholderTextProperty)
        {
            InvalidateMeasure();
        }
        else if (change.Property == PlaceholderForegroundProperty || change.Property == ForegroundProperty ||
                 change.Property == FontFamilyProperty || change.Property == FontSizeProperty ||
                 change.Property == PaddingProperty)
        {
            _chromeWidth = 0;
            _placeholderOverlay?.InvalidateMeasure();
            _placeholderOverlay?.InvalidateVisual();
        }
        else if (_caretHold is { } hold && !_normalizing &&
                 (change.Property == SelectionStartProperty || change.Property == SelectionEndProperty ||
                  change.Property == CaretIndexProperty) &&
                 (SelectionStart != hold || SelectionEnd != hold))
        {
            // The Android IME puts the caret at "insert point + typed length" after handing
            // us the text, unaware of the separator we just added; keep ours instead.
            _normalizing = true;
            try { SelectionStart = SelectionEnd = CaretIndex = Math.Min(hold, (Text ?? string.Empty).Length); }
            finally { _normalizing = false; }
        }
    }

    private void UpdateWatermark()
    {
        if (_watermark is null) return;
        // Keep the watermark upright and lift it clear of the "_" underscores when shown.
        _watermark.SetCurrentValue(TextElement.FontStyleProperty, FontStyle.Normal);
        _watermark.Margin = IsFixedMode ? new Thickness(0, -3, 0, 3) : default;
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        // Insert ourselves: TextBox would move the caret after we re-format.
        e.Handled = true;
        if (!IsReadOnly) Insert(e.Text ?? string.Empty);
    }

    private MenuFlyout CreateEditingFlyout()
    {
        MenuItem Item(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            return item;
        }

        var cut = Item(Strings.Hex_Cut, Cut);
        var copy = Item(Strings.Hex_Copy, Copy);
        var paste = Item(Strings.Hex_Paste, Paste);
        var delete = Item(Strings.Common_Delete, () =>
        {
            if (!IsReadOnly && SelectionStart != SelectionEnd)
                Delete(forward: false, wholeWord: false);
        });
        var selectAll = Item(Strings.Hex_SelectAll, SelectAll);
        var flyout = new HexEditingFlyout
        {
            // A touch on either selection handle must start dragging even with the menu open.
            OverlayDismissEventPassThrough = true,
            Items = { cut, copy, paste, delete, new Separator(), selectAll },
        };
        flyout.Opening += (_, _) =>
        {
            cut.IsEnabled = CanCut;
            copy.IsEnabled = CanCopy;
            paste.IsEnabled = CanPaste;
            delete.IsEnabled = !IsReadOnly && SelectionStart != SelectionEnd;
            selectAll.IsEnabled = !string.IsNullOrEmpty(Text);
        };
        return flyout;
    }

    private async void OnPasting(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var clipboard = (e as PastingFromClipboardEventArgs)?.Clipboard ?? TopLevel.GetTopLevel(this)?.Clipboard;
        if (IsReadOnly || clipboard is null) return;
        var original = Text ?? string.Empty;
        var range = SelectionRange(original);
        string? text;
        try { text = await clipboard.TryGetTextAsync(); }
        catch { return; }
        if (text is null || IsReadOnly || (Text ?? string.Empty) != original || SelectionRange(original) != range) return;
        var trimmed = text.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[2..];
        Insert(trimmed);
    }

    private async void OnCutting(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var text = Text ?? string.Empty;
        var (start, end) = SelectionRange(text);
        if (IsReadOnly || start == end || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(text[start..end]); }
        catch { return; }
        if (IsReadOnly || (Text ?? string.Empty) != text || SelectionRange(text) != (start, end)) return;
        Delete(forward: false, wholeWord: false);
    }

    private (int Start, int End) SelectionRange(string text)
    {
        int start = Math.Min(SelectionStart, SelectionEnd), end = Math.Max(SelectionStart, SelectionEnd);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        return (start, end);
    }

    /// <summary>Puts hex digits at the caret (replacing the selection); overwrites once the value is full.</summary>
    private void Insert(string input)
    {
        var digits = new string(input.Where(Uri.IsHexDigit).ToArray());
        if (digits.Length == 0) return;

        var text = Text ?? string.Empty;
        var (start, end) = SelectionRange(text);
        var before = text[..start];

        if (IsFixedMode)
        {
            var maxDigits = MaxBytes * 2;
            var selDigits = DigitCount(text[start..end]);
            var remainingCapacity = maxDigits - DigitCount(before);
            if (remainingCapacity <= 0) return;
            if (digits.Length > remainingCapacity) digits = digits[..remainingCapacity];

            string replacement;
            if (start == end)
            {
                // Always overwrite existing digits at the caret so middle typing never shifts bytes.
                for (var need = digits.Length; need > 0 && end < text.Length; end++)
                    if (Uri.IsHexDigit(text[end])) need--;
                replacement = digits;
            }
            else if (end < text.Length)
            {
                // Preserve alignment of trailing bytes when replacing a middle selection.
                if (digits.Length < selDigits)
                    replacement = digits + new string('0', selDigits - digits.Length);
                else
                {
                    for (var extra = digits.Length - selDigits; extra > 0 && end < text.Length; end++)
                        if (Uri.IsHexDigit(text[end])) extra--;
                    replacement = digits;
                }
            }
            else
            {
                replacement = digits;
            }

            Remember();
            Normalize(before + replacement + text[end..], DigitCount(before) + digits.Length);
            HoldCaret();
            return;
        }

        if (MaxBytes > 0)
        {
            var room = MaxBytes * 2 - DigitCount(text) + DigitCount(text[start..end]);
            for (var extra = digits.Length - room; extra > 0 && end < text.Length; end++)
                if (Uri.IsHexDigit(text[end])) extra--;
        }

        Remember();
        Normalize(before + digits + text[end..], DigitCount(before) + digits.Length);
        HoldCaret();
    }

    internal void ReleaseCaretHold() => _caretHold = null;

    private void HoldCaret()
    {
        // Hold the caret until the input method has finished this edit.
        var posted = _caretHold is not null;
        _caretHold = CaretIndex;
        if (!posted) Dispatcher.UIThread.Post(() => _caretHold = null);
    }

    /// <summary>Removes the selection, or one digit (or byte when <paramref name="wholeWord"/>) next to the caret.</summary>
    private void Delete(bool forward, bool wholeWord)
    {
        var text = Text ?? string.Empty;
        var (start, end) = SelectionRange(text);
        if (start == end)
        {
            if (forward)
            {
                if (end < text.Length && text[end] == ' ') end++;
                if (wholeWord)
                {
                    while (end < text.Length && text[end] != ' ') end++;
                }
                else if (end < text.Length) end++;
            }
            else
            {
                if (start > 0 && text[start - 1] == ' ') start--;
                if (wholeWord)
                {
                    while (start > 0 && text[start - 1] != ' ') start--;
                }
                else if (start > 0) start--;
            }
        }
        if (start == end) return;

        Remember();
        // Do not hold the caret: Android IME's DeleteRegionCommand moves Selection to the deletion point right after Key.Delete.
        _caretHold = null;
        var before = text[..start];

        if (IsFixedMode && end < text.Length)
        {
            // Deleting in the middle zeroes those nibbles so subsequent bytes stay aligned.
            var cleared = ZeroHexDigits(text[start..end]);
            var targetDigits = forward && SelectionStart == SelectionEnd
                ? DigitCount(text[..end])
                : DigitCount(before);
            Normalize(before + cleared + text[end..], targetDigits);
            return;
        }

        Normalize(before + text[end..], DigitCount(before));
    }

    private static string ZeroHexDigits(string segment)
    {
        var sb = new StringBuilder(segment.Length);
        foreach (var ch in segment) sb.Append(Uri.IsHexDigit(ch) ? '0' : ch);
        return sb.ToString();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        _caretHold = null;
        base.OnPointerPressed(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // TextBox's own undo doesn't see our re-formatting, so keep a simple history here.
        var cmd = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (cmd && e.Key == Key.Z)
        {
            e.Handled = true;
            _caretHold = null;
            if (_undo.Count > 0)
            {
                var (t, caret) = _undo[^1];
                _undo.RemoveAt(_undo.Count - 1);
                Text = t;
                SelectionStart = SelectionEnd = CaretIndex = Math.Min(caret, t.Length);
            }
            return;
        }
        if (e.Key is Key.Back or Key.Delete)
        {
            // Delete ourselves: TextBox moves the caret (and presenter) to the pre-normalized index,
            // which lands past the end once Normalize trims a trailing separator and pulls the caret into the last byte.
            e.Handled = true;
            if (!IsReadOnly)
            {
                var wholeWordMod = Application.Current?.PlatformSettings?.HotkeyConfiguration.WholeWordTextActionModifiers
                    ?? KeyModifiers.Control;
                Delete(e.Key == Key.Delete, e.KeyModifiers.HasFlag(wholeWordMod));
            }
            return;
        }
        _caretHold = null;
        base.OnKeyDown(e);
    }

    private void Remember()
    {
        var text = Text ?? string.Empty;
        if (_undo.Count > 0 && _undo[^1].Text == text) return;
        _undo.Add((text, CaretIndex));
        if (_undo.Count > 50) _undo.RemoveAt(0);
    }

    private static int DigitCount(string s) => s.Count(Uri.IsHexDigit);

    internal int CurrentDigitCount() => DigitCount(Text ?? string.Empty);

    private static string FullTemplateText(int bytes) =>
        bytes <= 0 ? string.Empty : string.Join(' ', Enumerable.Repeat("__", bytes));

    internal string? FixedPlaceholderFor(string? text)
    {
        if (!IsFixedMode) return null;
        var current = text ?? string.Empty;
        var template = FullTemplateText(MaxBytes);
        if (current.Length >= template.Length) return null;
        return string.Concat(current, template.AsSpan(current.Length));
    }

    private IBrush ResolvePlaceholderBrush() =>
        PlaceholderForeground
        ?? _watermark?.GetValue(TextBlock.ForegroundProperty)
        ?? Brushes.Gray;

    /// <summary>
    /// Re-formats <paramref name="raw"/> as "AA BB CC" and, when given, puts the
    /// caret after that many digits.
    /// </summary>
    private void Normalize(string? raw = null, int? caretDigits = null)
    {
        if (_normalizing) return;
        var text = raw ?? Text ?? string.Empty;

        var clean = new string(text.Where(c => !char.IsWhiteSpace(c) && c != ':' && c != '-').ToArray());
        if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean[2..];
        var digits = new string(clean.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        // Only typed / pasted input is capped. A value set from outside is kept whole (flagged by the
        // counter): a binding may hand over a longer ID before ByteLengths catches up with its type.
        if (raw is not null && MaxBytes > 0 && digits.Length > MaxBytes * 2) digits = digits[..(MaxBytes * 2)];

        var sb = new StringBuilder(digits.Length * 3 / 2);
        for (var i = 0; i < digits.Length; i++)
        {
            if (i > 0 && i % 2 == 0) sb.Append(' ');
            sb.Append(digits[i]);
        }
        var formatted = sb.ToString();

        if (formatted != Text || caretDigits is not null)
        {
            var want = caretDigits ?? DigitCount(text[..Math.Min(CaretIndex, text.Length)]);
            _normalizing = true;
            try
            {
                if (formatted != Text) Text = formatted;
                int caret = 0, seen = 0;
                while (caret < formatted.Length && seen < want)
                    if (Uri.IsHexDigit(formatted[caret++])) seen++;
                // Hop over the separator after a complete byte so typing continues naturally.
                if (caret < formatted.Length && formatted[caret] == ' ' && seen % 2 == 0) caret++;
                SelectionStart = SelectionEnd = CaretIndex = caret;
            }
            finally { _normalizing = false; }
        }

        ByteCount = (digits.Length + 1) / 2;
        UpdateCounter(digits.Length);
    }

    private void UpdateCounter(int digits = 0)
    {
        var odd = digits % 2 != 0;
        var badLength = digits > 0 && _lengths.Length > 0 && !_lengths.Contains(digits / 2);
        PseudoClasses.Set(":invalid", odd || badLength || IsInvalid);

        _counter.Text = $"{(digits + 1) / 2}";
        _counterChip.IsVisible = true;
        ToolTip.SetTip(_counterChip, _lengths.Length > 0 ? string.Format(Strings.Hex_ExpectedBytes, string.Join(", ", _lengths)) : null);
    }

    private static IReadOnlyList<ValueSpan<TextRunProperties>>? BuildSpaceOverrides(
        string text, Typeface typeface, double fontSize, IBrush? foreground,
        int selectionStart = 0, int selectionEnd = 0, IBrush? selectionForeground = null)
    {
        List<ValueSpan<TextRunProperties>>? spans = null;
        GenericTextRunProperties? spaceProps = null;
        GenericTextRunProperties? selectedProps = null;
        GenericTextRunProperties? selectedSpaceProps = null;
        for (var i = 0; i < text.Length; i++)
        {
            var selected = selectionForeground is not null && i >= selectionStart && i < selectionEnd;
            if (text[i] == ' ')
            {
                var props = selected
                    ? selectedSpaceProps ??= new GenericTextRunProperties(typeface, Math.Max(1, fontSize * SpaceScale), null, selectionForeground)
                    : spaceProps ??= new GenericTextRunProperties(typeface, Math.Max(1, fontSize * SpaceScale), null, foreground);
                spans ??= [];
                spans.Add(new ValueSpan<TextRunProperties>(i, 1, props));
            }
            else if (selected)
            {
                selectedProps ??= new GenericTextRunProperties(typeface, fontSize, null, selectionForeground);
                var start = i;
                while (i + 1 < selectionEnd && i + 1 < text.Length && text[i + 1] != ' ') i++;
                spans ??= [];
                spans.Add(new ValueSpan<TextRunProperties>(start, i - start + 1, selectedProps));
            }
        }
        return spans;
    }

    private static IReadOnlyList<ValueSpan<TextRunProperties>> BuildFixedPlaceholderOverrides(
        string full, int prefixLength, Typeface typeface, double fontSize, IBrush placeholderBrush)
    {
        var spans = new List<ValueSpan<TextRunProperties>>();
        var hiddenProps = new GenericTextRunProperties(typeface, fontSize, null, Brushes.Transparent);
        var hiddenSpaceProps = new GenericTextRunProperties(
            typeface, Math.Max(1, fontSize * SpaceScale), null, Brushes.Transparent);
        var placeholderSpaceProps = new GenericTextRunProperties(
            typeface, Math.Max(1, fontSize * SpaceScale), null, placeholderBrush);

        for (var i = 0; i < full.Length; i++)
        {
            var isSpace = full[i] == ' ';
            if (i < prefixLength)
                spans.Add(new ValueSpan<TextRunProperties>(i, 1, isSpace ? hiddenSpaceProps : hiddenProps));
            else if (isSpace)
                spans.Add(new ValueSpan<TextRunProperties>(i, 1, placeholderSpaceProps));
        }
        return spans;
    }

    private sealed class HexEditingFlyout : MenuFlyout
    {
        private const double TouchHandleClearance = 44;

        protected override bool ShowAtCore(Control placementTarget, bool showAtPointer = false)
        {
            // Avalonia supplies a custom placement at the selection handles for touch editing.
            if (Placement != PlacementMode.Custom || CustomPopupPlacementCallback is not { } placeAtSelection)
                return base.ShowAtCore(placementTarget, showAtPointer);

            OverlayInputPassThroughElement = TextSelectorLayer.GetTextSelectorLayer(placementTarget);
            CustomPopupPlacementCallback = placement =>
            {
                placeAtSelection(placement);
                if (TopLevel.GetTopLevel(placementTarget) is not { } root) return;

                // Place the menu above the selection or below the field and its touch handles.
                // If space is tight, let the menu scroll instead of covering the handles.
                var above = placementTarget.TranslatePoint(placement.Offset, root)?.Y ?? 0;
                var belowOffset = placementTarget.Bounds.Height + TouchHandleClearance;
                var belowStart = placementTarget.TranslatePoint(new Point(placement.Offset.X, belowOffset), root)?.Y
                    ?? root.ClientSize.Height;
                var below = root.ClientSize.Height - belowStart;
                if (above >= placement.PopupSize.Height || above >= below)
                    placement.Gravity = PopupGravity.Top;
                else
                {
                    placement.Gravity = PopupGravity.Bottom;
                    placement.Offset = placement.Offset.WithY(belowOffset);
                }
                placement.ConstraintAdjustment = PopupPositionerConstraintAdjustment.SlideX |
                    PopupPositionerConstraintAdjustment.ResizeX | PopupPositionerConstraintAdjustment.ResizeY;
            };

            try { return base.ShowAtCore(placementTarget, showAtPointer); }
            finally
            {
                CustomPopupPlacementCallback = placeAtSelection;
                OverlayInputPassThroughElement = null;
            }
        }
    }

    private sealed class HexBoxTemplate(IControlTemplate inner) : IControlTemplate
    {
        public TemplateResult<Control>? Build(TemplatedControl param)
        {
            var result = inner.Build(param);
            if (result is null || param is not HexBox box) return result;
            if (result.NameScope.Find<TextPresenter>("PART_TextPresenter") is { } old && old is not HexTextPresenter)
            {
                var presenter = box.AttachPresenter(old);
                if (presenter is not null)
                {
                    var scope = new NameScope();
                    foreach (var visual in result.Result.GetVisualDescendants())
                    {
                        if (visual is Control { Name: { Length: > 0 } name } named &&
                            scope.Find(name) is null &&
                            ReferenceEquals(result.NameScope.Find(name), named))
                        {
                            scope.Register(name, named);
                        }
                    }
                    if (scope.Find("PART_TextPresenter") is null)
                        scope.Register("PART_TextPresenter", presenter);
                    // Inner ScrollContentPresenter children aren't in the visual tree yet during Build(),
                    // so copy named placeholder parts directly from the inner NameScope.
                    foreach (var partName in TemplatePartNames)
                    {
                        if (scope.Find(partName) is null && result.NameScope.Find(partName) is { } target)
                            scope.Register(partName, target);
                    }
                    scope.Complete();
                    return new TemplateResult<Control>(result.Result, scope);
                }
            }
            return result;
        }
    }

    private sealed class HexTextPresenter(HexBox owner) : TextPresenter
    {
        private Size _constraint = new(double.PositiveInfinity, double.PositiveInfinity);

        internal Size Constraint => _constraint;

        internal void RefreshLayout() => InvalidateTextLayout();

        protected override Size MeasureOverride(Size availableSize)
        {
            _constraint = availableSize;
            var size = base.MeasureOverride(availableSize);
            if (owner.MaxBytes > 0 && owner.CurrentDigitCount() <= owner.MaxBytes * 2)
            {
                var full = Math.Ceiling(owner.TextWidth(FullTemplateText(owner.MaxBytes), halfSpaces: true)) + 1;
                return new Size(Math.Min(full, availableSize.Width), size.Height);
            }
            return size;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            _constraint = finalSize;
            return base.ArrangeOverride(finalSize);
        }

        protected override TextLayout CreateTextLayout()
        {
            if (!string.IsNullOrEmpty(PreeditText) || (PasswordChar != '\0' && !RevealPassword)) return base.CreateTextLayout();
            var text = Text ?? string.Empty;
            if (!text.Contains(' ')) return base.CreateTextLayout();

            var typeface = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
            var maxWidth = TextWrapping == TextWrapping.NoWrap
                ? double.PositiveInfinity
                : Math.Max(0, double.IsInfinity(_constraint.Width) ? double.PositiveInfinity : _constraint.Width);
            var maxHeight = double.IsInfinity(_constraint.Height) ? double.PositiveInfinity : _constraint.Height;
            var overrides = BuildSpaceOverrides(text, typeface, FontSize, Foreground,
                Math.Min(SelectionStart, SelectionEnd), Math.Max(SelectionStart, SelectionEnd),
                ShowSelectionHighlight ? SelectionForegroundBrush : null);
            return new TextLayout(
                text,
                typeface,
                FontSize,
                Foreground,
                TextAlignment,
                TextWrapping,
                TextTrimming.None,
                null,
                FlowDirection,
                maxWidth,
                maxHeight,
                LineHeight,
                LetterSpacing,
                0,
                FontFeatures,
                overrides);
        }
    }

    private sealed class HexPlaceholderOverlay(HexBox owner, HexTextPresenter presenter) : Control
    {
        protected override Size MeasureOverride(Size availableSize)
        {
            if (!HasFontManager() || !string.IsNullOrEmpty(presenter.PreeditText) || owner.FixedPlaceholderFor(presenter.Text) is null)
                return default;
            var typeface = new Typeface(presenter.FontFamily, presenter.FontStyle, presenter.FontWeight, presenter.FontStretch);
            var h = new FormattedText("_", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, presenter.FontSize, null).Height;
            return new Size(0, h);
        }

        public override void Render(DrawingContext context)
        {
            if (!string.IsNullOrEmpty(presenter.PreeditText) || owner.FixedPlaceholderFor(presenter.Text) is not { } full)
                return;

            var text = presenter.Text ?? string.Empty;
            var typeface = new Typeface(presenter.FontFamily, presenter.FontStyle, presenter.FontWeight, presenter.FontStretch);
            var placeholderBrush = owner.ResolvePlaceholderBrush();
            var overrides = BuildFixedPlaceholderOverrides(full, text.Length, typeface, presenter.FontSize, placeholderBrush);
            var constraint = presenter.Constraint;
            var maxWidth = presenter.TextWrapping == TextWrapping.NoWrap
                ? double.PositiveInfinity
                : Math.Max(0, double.IsInfinity(constraint.Width) ? double.PositiveInfinity : constraint.Width);
            var maxHeight = double.IsInfinity(constraint.Height) ? double.PositiveInfinity : constraint.Height;
            using var layout = new TextLayout(
                full,
                typeface,
                presenter.FontSize,
                placeholderBrush,
                presenter.TextAlignment,
                presenter.TextWrapping,
                TextTrimming.None,
                null,
                presenter.FlowDirection,
                maxWidth,
                maxHeight,
                presenter.LineHeight,
                presenter.LetterSpacing,
                0,
                presenter.FontFeatures,
                overrides);
            layout.Draw(context, default);
        }
    }
}
