using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ChameLab.Controls;

/// <summary>Uses the detailed text only when it fits at the current font size.</summary>
public class AdaptiveTextBlock : TextBlock
{
    public static readonly StyledProperty<string?> ShortTextProperty =
        AvaloniaProperty.Register<AdaptiveTextBlock, string?>(nameof(ShortText));

    public static readonly StyledProperty<string?> LongTextProperty =
        AvaloniaProperty.Register<AdaptiveTextBlock, string?>(nameof(LongText));

    static AdaptiveTextBlock() => AffectsMeasure<AdaptiveTextBlock>(ShortTextProperty, LongTextProperty);

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public string? ShortText
    {
        get => GetValue(ShortTextProperty);
        set => SetValue(ShortTextProperty, value);
    }

    public string? LongText
    {
        get => GetValue(LongTextProperty);
        set => SetValue(LongTextProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var detailed = LongText ?? ShortText ?? string.Empty;
        var width = TextWidth(this, detailed);
        var shown = width <= Math.Max(0, availableSize.Width - Padding.Left - Padding.Right)
            ? detailed : ShortText ?? string.Empty;
        if (Text != shown) SetCurrentValue(TextProperty, shown);
        return base.MeasureOverride(availableSize);
    }

    internal double RequiredWidth(bool detailed) => TextWidth(this, detailed ? LongText ?? ShortText : ShortText)
        + Padding.Left + Padding.Right + Margin.Left + Margin.Right;

    internal static double TextWidth(TextBlock block, string? text) => string.IsNullOrEmpty(text) ? 0
        : new FormattedText(text, CultureInfo.CurrentCulture, block.FlowDirection,
            new Typeface(block.FontFamily, block.FontStyle, block.FontWeight, block.FontStretch),
            block.FontSize, null).WidthIncludingTrailingWhitespace;
}
