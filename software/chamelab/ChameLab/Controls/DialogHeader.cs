using Avalonia;
using Avalonia.Controls.Primitives;
using Avalonia.Media;

namespace ChameLab.Controls;

/// <summary>An action icon and wrapping title, followed by the dialog's separator.</summary>
public class DialogHeader : TemplatedControl
{
    public static readonly StyledProperty<string?> TitleProperty =
        AvaloniaProperty.Register<DialogHeader, string?>(nameof(Title));

    public static readonly StyledProperty<Geometry?> IconProperty =
        AvaloniaProperty.Register<DialogHeader, Geometry?>(nameof(Icon));

    public string? Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public Geometry? Icon { get => GetValue(IconProperty); set => SetValue(IconProperty, value); }
}
