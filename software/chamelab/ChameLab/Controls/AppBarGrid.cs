using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace ChameLab.Controls;

/// <summary>
/// Keeps the app bar whole until its contents need room, then hides details in order,
/// smoothly narrows the resource meters, and scales the bar horizontally only as a last resort.
/// </summary>
public class AppBarGrid : Grid
{
    private const double MinResourceMeterWidth = 32;
    private const double MaxResourceMeterWidth = 76;

    private static readonly string[] Steps = ["hide-disconnect-label", "hide-connection-label"];
    private readonly ScaleTransform _scale = new(1, 1);
    private double _unscaledWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        var meters = this.GetVisualDescendants().OfType<ProgressBar>()
            .Where(meter => meter.Classes.Contains("header-resource-meter")).ToArray();
        var hasVisibleMeters = meters.Any(IsVisibleInBar);

        foreach (var step in Steps) SetStep(step, false);
        SetMeterWidth(meters, MaxResourceMeterWidth);

        var desired = base.MeasureOverride(Size.Infinity);

        // 1. Collapse the Disconnect label, then hide connected device info.
        foreach (var step in Steps)
        {
            if (desired.Width <= availableSize.Width)
            {
                _unscaledWidth = 0;
                return base.MeasureOverride(availableSize);
            }

            SetStep(step, true);
            desired = base.MeasureOverride(Size.Infinity);
        }

        if (desired.Width <= availableSize.Width)
        {
            _unscaledWidth = 0;
            return base.MeasureOverride(availableSize);
        }

        // 2. Smoothly narrow the resource meters from their full width down to their minimum.
        if (hasVisibleMeters)
        {
            SetMeterWidth(meters, MinResourceMeterWidth);
            desired = base.MeasureOverride(Size.Infinity);
            if (desired.Width <= availableSize.Width)
            {
                FitMeterWidth(meters, availableSize.Width, desired.Width);
                _unscaledWidth = 0;
                return base.MeasureOverride(availableSize);
            }
        }

        // 3. Last resort: keep the logo and remaining controls intact and smoothly scale the bar horizontally.
        _unscaledWidth = desired.Width;
        return new Size(Math.Min(desired.Width, availableSize.Width), desired.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var layoutWidth = Math.Max(_unscaledWidth, finalSize.Width);
        base.ArrangeOverride(new Size(layoutWidth, finalSize.Height));
        if (_unscaledWidth > finalSize.Width && layoutWidth > 0)
        {
            RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
            _scale.ScaleX = finalSize.Width / layoutWidth;
            RenderTransform = _scale;
        }
        else
        {
            _scale.ScaleX = 1;
            if (ReferenceEquals(RenderTransform, _scale)) RenderTransform = null;
        }
        return finalSize;
    }

    private bool IsVisibleInBar(Visual visual)
    {
        for (Visual? current = visual; current is not null && current != this; current = current.GetVisualParent())
        {
            if (!current.IsVisible) return false;
        }
        return true;
    }

    private void FitMeterWidth(ProgressBar[] meters, double availableWidth, double minMeterDesiredWidth)
    {
        var width = Math.Clamp(MinResourceMeterWidth + availableWidth - minMeterDesiredWidth,
            MinResourceMeterWidth, MaxResourceMeterWidth);
        SetMeterWidth(meters, width);
        var desired = base.MeasureOverride(Size.Infinity);
        if (desired.Width > availableWidth && width > MinResourceMeterWidth)
        {
            width = Math.Clamp(width - (desired.Width - availableWidth),
                MinResourceMeterWidth, MaxResourceMeterWidth);
            SetMeterWidth(meters, width);
        }
    }

    private void SetMeterWidth(ProgressBar[] meters, double width)
    {
        if (meters.All(meter => !double.IsNaN(meter.Width) && Math.Abs(meter.Width - width) < 1e-4)) return;
        foreach (var meter in meters) meter.Width = width;
        InvalidateChildMeasurements();
    }

    private void SetStep(string step, bool enabled)
    {
        if (Classes.Contains(step) == enabled) return;
        Classes.Set(step, enabled);
        InvalidateChildMeasurements();
    }

    private void InvalidateChildMeasurements()
    {
        // Nested layout changes must reach the Grid's cached child measurements immediately.
        foreach (var child in this.GetVisualDescendants().OfType<Layoutable>())
            child.InvalidateMeasure();
    }
}
