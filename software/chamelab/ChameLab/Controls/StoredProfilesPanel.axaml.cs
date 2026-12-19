using System.Linq;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ChameLab.Behaviors;

namespace ChameLab.Controls;

public partial class StoredProfilesPanel : UserControl
{
    private ListReorder? _reorder;
    public StoredProfilesPanel() => InitializeComponent();

    private void OnListLoaded(object? sender, RoutedEventArgs args)
    {
        if (sender is ListBox list && list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll)
            _reorder ??= new ListReorder(list, scroll);
    }
}
