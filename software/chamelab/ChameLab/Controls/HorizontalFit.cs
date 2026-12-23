using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ChameLab.Controls;

/// <summary>Keeps a single line at its natural height, scaling its width down only when needed.</summary>
public class HorizontalFit : Decorator
{
    private readonly ScaleTransform _scale = new(1, 1);

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Child is not { } child) return default;
        child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
        return new Size(Math.Min(child.DesiredSize.Width, availableSize.Width), child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child) return finalSize;
        var width = Math.Max(child.DesiredSize.Width, finalSize.Width);
        child.Arrange(new Rect(0, 0, width, finalSize.Height));
        child.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);
        child.RenderTransform = _scale;
        _scale.ScaleX = width > 0 ? finalSize.Width / width : 1;
        return finalSize;
    }
}
