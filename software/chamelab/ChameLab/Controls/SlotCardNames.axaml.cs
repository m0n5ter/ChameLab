using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

/// <summary>
/// Renders the card names of one slot band on a single line with subtle vertical dividers
/// and a thin rounded border around the currently active card.
/// </summary>
public partial class SlotCardNames : UserControl
{
    public static readonly StyledProperty<IReadOnlyList<SlotCardNameItem>?> ItemsProperty =
        AvaloniaProperty.Register<SlotCardNames, IReadOnlyList<SlotCardNameItem>?>(nameof(Items));

    private IReadOnlyList<SlotCardNameItem>? _shown;

    public SlotCardNames() => InitializeComponent();

    public IReadOnlyList<SlotCardNameItem>? Items
    {
        get => GetValue(ItemsProperty);
        set => SetValue(ItemsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ItemsProperty) return;
        var next = Items;
        if (Same(_shown, next)) return;
        _shown = next;
        List.ItemsSource = next;
    }

    private static bool Same(IReadOnlyList<SlotCardNameItem>? a, IReadOnlyList<SlotCardNameItem>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}
