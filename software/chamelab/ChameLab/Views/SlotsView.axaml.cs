using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Runtime.CompilerServices;
using ChameLab.Behaviors;
using ChameLab.ViewModels;

namespace ChameLab.Views;

public partial class SlotsView : UserControl
{
    private readonly ConditionalWeakTable<ListBox, ListReorder> _lfReorders = new();

    private void OnSlotCardListLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is ListBox { DataContext: IReorderableList } list && list.FindAncestorOfType<ScrollViewer>() is { } scroll)
            _lfReorders.GetValue(list, key => new ListReorder(key, scroll));
    }

    private void OnSlotCardDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not ListBox list) return;
        if (list.DataContext is IDoubleClickList && e.Pointer.Type != PointerType.Touch) return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext
            is SlotCardViewModel { HasReadCard: true } card && card.OpenCommand.CanExecute(null))
        {
            card.OpenCommand.Execute(null);
            e.Handled = true;
        }
    }
    public SlotsView()
    {
        InitializeComponent();
        // Opening slots with a click, and dropping one onto another to swap them.
        _ = new ListReorder(SlotList, ListScroll);
        // The card picker opens ready to search.
        PickerDialog.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && PickerDialog.IsVisible)
                Picker.FocusFilter();
        };
        // The page only opens a slot by itself while the list and the details fit side by side.
        Split.Classes.CollectionChanged += (_, _) => SyncSinglePane();
        DataContextChanged += (_, _) => SyncSinglePane();
    }

    private void SyncSinglePane()
    {
        if (DataContext is SlotsViewModel vm) vm.IsSinglePane = Split.Classes.Contains("single");
    }

    // Picking a swatch closes the palette flyout it lives in.
    private void OnSwatchTapped(object? sender, TappedEventArgs e)
    {
        // The flyout's popup is logically parented to the button that opened it.
        if (sender is Control c && c.FindLogicalAncestorOfType<Button>() is { Flyout: { } flyout })
            flyout.Hide();
    }
}
