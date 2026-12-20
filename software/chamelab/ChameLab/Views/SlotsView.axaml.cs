using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Linq;
using System.Runtime.CompilerServices;
using ChameLab.Behaviors;
using ChameLab.ViewModels;

namespace ChameLab.Views;

public partial class SlotsView : UserControl
{
    public const double CompactSlotNumberHeight = 20;
    private const double WideSlotCardMinWidth = 280;

    private readonly ConditionalWeakTable<ListBox, ListReorder> _lfReorders = new();
    private bool _suppressEditorBringIntoView;
    private int _editorScrollVersion;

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
        ListScroll.LayoutUpdated += (_, _) => UpdateSlotLayout();
        // The card picker opens ready to search.
        PickerDialog.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && PickerDialog.IsVisible)
                Picker.FocusFilter();
        };
        // Suppress automatic BringIntoView requests while a newly opened slot performs its first layout pass.
        EditorContent.AddHandler(RequestBringIntoViewEvent, (_, e) =>
        {
            if (_suppressEditorBringIntoView) e.Handled = true;
        });
        // Every newly opened slot starts at the top of the editor pane.
        EditorScroll.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty || !EditorScroll.IsVisible) return;
            var version = ++_editorScrollVersion;
            _suppressEditorBringIntoView = true;
            EditorScroll.Offset = default;
            Dispatcher.UIThread.Post(() =>
            {
                if (version != _editorScrollVersion) return;
                EditorScroll.Offset = default;
                _suppressEditorBringIntoView = false;
            }, DispatcherPriority.ContextIdle);
        };
        // The page only opens a slot by itself while the list and the details fit side by side.
        Split.Classes.CollectionChanged += (_, _) => SyncSinglePane();
        DataContextChanged += (_, _) => SyncSinglePane();
    }

    private void UpdateSlotLayout()
    {
        if (SlotList.Classes.Contains("list"))
        {
            SlotList.Classes.Set("compactcards", false);
            SlotList.Classes.Set("shownumbers", false);
            return;
        }
        var viewportHeight = ListScroll.Viewport.Height;
        if (!ListScroll.IsEffectivelyVisible || viewportHeight <= 0 ||
            SlotList.ItemsPanelRoot is not UniformGrid { Columns: > 0 } grid || grid.Bounds.Width <= 0) return;

        // The editor can leave little room for two cards even when the window is wide.
        var cardWidth = (grid.Bounds.Width - (grid.Columns - 1) * grid.ColumnSpacing) / grid.Columns;
        var compact = cardWidth < WideSlotCardMinWidth ||
            SlotList.GetLogicalAncestors().OfType<StyledElement>().Any(ancestor => ancestor.Classes.Contains("compact"));
        if (compact != SlotList.Classes.Contains("compactcards"))
        {
            SlotList.Classes.Set("compactcards", compact);
            SlotList.Classes.Set("shownumbers", false);
            return;
        }
        if (!compact) return;

        // Top alignment keeps DesiredSize at the list's natural height. When the numbers are hidden,
        // add one label's height per row to decide whether the numbered list would fit.
        var rows = (SlotList.ItemCount + grid.Columns - 1) / grid.Columns;
        var numberedHeight = SlotList.DesiredSize.Height;
        if (!SlotList.Classes.Contains("shownumbers")) numberedHeight += rows * CompactSlotNumberHeight;
        SlotList.Classes.Set("shownumbers", numberedHeight <= viewportHeight);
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
