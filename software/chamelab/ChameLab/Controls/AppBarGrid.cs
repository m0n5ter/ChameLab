using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace ChameLab.Controls;

/// <summary>Keeps the app bar whole until its contents need room, then hides details in order.</summary>
public class AppBarGrid : Grid
{
    private const double MinResourceMeterWidth = 32;
    private const double MaxResourceMeterWidth = 76;
    private static readonly string[] Steps =
        ["hide-disconnect-label", "hide-connection-label", "compact-header", "hide-logo"];

    protected override Size MeasureOverride(Size availableSize)
    {
        var meters = this.GetVisualDescendants().OfType<ProgressBar>()
            .Where(meter => meter.Classes.Contains("header-resource-meter")).ToArray();
        foreach (var step in Steps) SetStep(step, false);
        SetMeterWidth(meters, MaxResourceMeterWidth);
        var desired = base.MeasureOverride(Size.Infinity);
        var metersNarrowed = false;
        foreach (var step in Steps)
        {
            if (desired.Width <= availableSize.Width) break;
            // Tighten the header spacing before shortening the meters, and reserve their
            // minimum width before deciding whether the logo still fits.
            if (step == "hide-logo" && meters.Length > 0)
            {
                SetMeterWidth(meters, MinResourceMeterWidth);
                metersNarrowed = true;
                desired = base.MeasureOverride(Size.Infinity);
                if (desired.Width <= availableSize.Width) break;
            }
            SetStep(step, true);
            desired = base.MeasureOverride(Size.Infinity);
        }
        if (metersNarrowed)
        {
            // The meters share a column, so its width can grow by the remaining space.
            var width = Math.Clamp(MinResourceMeterWidth + availableSize.Width - desired.Width,
                MinResourceMeterWidth, MaxResourceMeterWidth);
            SetMeterWidth(meters, width);
        }
        return base.MeasureOverride(availableSize);
    }

    private void SetMeterWidth(ProgressBar[] meters, double width)
    {
        if (meters.All(meter => meter.Width == width)) return;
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
