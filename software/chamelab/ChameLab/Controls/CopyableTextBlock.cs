using Avalonia;
using Avalonia.Controls;
using ChameLab.Behaviors;

namespace ChameLab.Controls;

public sealed class CopyableTextBlock : TextBlock
{
    public static readonly StyledProperty<string?> CopyTextProperty =
        AvaloniaProperty.Register<CopyableTextBlock, string?>(nameof(CopyText));

    public CopyableTextBlock()
    {
        CopyToClipboard.SetText(this, null);
    }

    public string? CopyText
    {
        get => GetValue(CopyTextProperty);
        set => SetValue(CopyTextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty || change.Property == CopyTextProperty)
            CopyToClipboard.SetText(this, CopyText ?? Text);
    }
}
