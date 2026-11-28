using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;

namespace ChameLab.Controls;

/// <summary>
/// A row of value buttons containing a vertical stack of labels and adaptive text.
/// Reserves each compact field's natural width, then expands fields from left to right.
/// </summary>
public class AdaptiveFieldRow : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<AdaptiveFieldRow, double>(nameof(Spacing), 6);

    static AdaptiveFieldRow() => AffectsMeasure<AdaptiveFieldRow>(SpacingProperty);

    private Control[] _fields = [];
    private double[] _widths = [];
    private double _layoutWidth;

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => MeasureFields(availableSize);

    private Size MeasureFields(Size availableSize)
    {
        var fields = Children.Where(c => c.IsVisible).ToArray();
        if (fields.Length == 0)
        {
            _fields = fields;
            _widths = [];
            _layoutWidth = 0;
            return default;
        }

        var gap = Math.Max(0, Spacing);
        var gaps = gap * (fields.Length - 1);
        var unbounded = double.IsPositiveInfinity(availableSize.Width);
        var budget = Math.Max(0, availableSize.Width - gaps);
        var widths = new double[fields.Length];
        var expanded = new double[fields.Length];
        for (var i = 0; i < fields.Length; i++)
        {
            // Initialize templates and inherited font styles at a bounded width. Reusing
            // the previous allocation avoids switching between long and short every pass.
            var seed = _fields.Length == fields.Length && ReferenceEquals(_fields[i], fields[i])
                ? _widths[i] : unbounded ? 0 : budget / fields.Length;
            fields[i].Measure(new Size(seed, availableSize.Height));
            widths[i] = FieldWidth(fields[i], detailed: false);
            expanded[i] = Math.Max(widths[i], FieldWidth(fields[i], detailed: true));
        }

        var used = widths.Sum();
        if (unbounded)
        {
            widths = expanded;
        }
        else if (used > budget)
        {
            // Extremely narrow containers still keep all fields in a single row.
            for (var i = 0; i < widths.Length; i++) widths[i] *= budget / used;
        }
        else
        {
            var remaining = budget - used;
            for (var i = 0; i < widths.Length; i++)
            {
                var extra = expanded[i] - widths[i];
                if (extra > remaining) continue;
                widths[i] = expanded[i];
                remaining -= extra;
            }
            // Fill the row without preventing any selected detailed value from fitting.
            var spare = remaining / widths.Length;
            for (var i = 0; i < widths.Length; i++) widths[i] += spare;
        }

        var height = 0d;
        for (var i = 0; i < fields.Length; i++)
        {
            fields[i].Measure(new Size(widths[i], availableSize.Height));
            height = Math.Max(height, fields[i].DesiredSize.Height);
        }
        _fields = fields;
        _widths = widths;
        _layoutWidth = widths.Sum() + gaps;
        return new Size(_layoutWidth, height);
    }

    private static double FieldWidth(Control field, bool detailed)
    {
        if (field is not Button { Content: StackPanel stack } button) return field.DesiredSize.Width;
        var content = 0d;
        foreach (var child in stack.Children.Where(c => c.IsVisible))
        {
            var width = child switch
            {
                AdaptiveTextBlock adaptive => adaptive.RequiredWidth(detailed),
                TextBlock text => AdaptiveTextBlock.TextWidth(text, text.Text)
                    + text.Padding.Left + text.Padding.Right + text.Margin.Left + text.Margin.Right,
                _ => child.DesiredSize.Width,
            };
            content = Math.Max(content, width);
        }
        // Round up for layout rounding and font rasterization at fractional display scales.
        return Math.Max(button.MinWidth, Math.Ceiling(content) + 1 + stack.Margin.Left + stack.Margin.Right
            + button.Padding.Left + button.Padding.Right + button.BorderThickness.Left + button.BorderThickness.Right)
            + button.Margin.Left + button.Margin.Right;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Math.Abs(finalSize.Width - _layoutWidth) > 0.5) MeasureFields(finalSize);
        var x = 0d;
        for (var i = 0; i < _fields.Length; i++)
        {
            _fields[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            x += _widths[i] + Math.Max(0, Spacing);
        }
        return finalSize;
    }
}
