using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace ChameLab.Behaviors;

/// <summary>Applies the theme's popup shadow to an in-window dialog border.</summary>
public static class DialogShadow
{
    public static readonly AttachedProperty<Color> ColorProperty =
        AvaloniaProperty.RegisterAttached<Border, Color>("Color", typeof(DialogShadow));

    public static readonly AttachedProperty<double> OpacityProperty =
        AvaloniaProperty.RegisterAttached<Border, double>("Opacity", typeof(DialogShadow));

    static DialogShadow()
    {
        ColorProperty.Changed.AddClassHandler<Border>((border, _) => Update(border));
        OpacityProperty.Changed.AddClassHandler<Border>((border, _) => Update(border));
        ThemeVariantScope.ActualThemeVariantProperty.Changed.AddClassHandler<Border>((border, _) =>
        {
            if (GetOpacity(border) > 0) Update(border);
        });
    }

    public static Color GetColor(Border border) => border.GetValue(ColorProperty);
    public static void SetColor(Border border, Color value) => border.SetValue(ColorProperty, value);

    public static double GetOpacity(Border border) => border.GetValue(OpacityProperty);
    public static void SetOpacity(Border border, double value) => border.SetValue(OpacityProperty, value);

    private static void Update(Border border)
    {
        var color = GetColor(border);
        var opacity = GetOpacity(border) * (border.ActualThemeVariant == ThemeVariant.Dark ? 2 : 1);

        BoxShadow Shadow(double offset, double blur, double spread, double strength) => new()
        {
            OffsetY = offset,
            Blur = blur,
            Spread = spread,
            Color = Color.FromArgb((byte)Math.Clamp(255 * opacity * strength, 0, 255), color.R, color.G, color.B),
        };

        border.SetCurrentValue(Border.BoxShadowProperty, new BoxShadows(
            Shadow(5, 5, -3, 0.20),
            [Shadow(8, 10, 1, 0.14), Shadow(3, 14, 2, 0.12)]));
    }
}
