using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Threading;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

/// <summary>The folder picker shared by the card and dictionary libraries and plugin dialogs.</summary>
public partial class FolderPicker : UserControl
{
    private bool _syncing;
    public static readonly StyledProperty<IEnumerable<FolderOption>?> RootOptionsProperty =
        AvaloniaProperty.Register<FolderPicker, IEnumerable<FolderOption>?>(nameof(RootOptions));
    public static readonly StyledProperty<IEnumerable<FolderOption>?> ItemsSourceProperty =
        AvaloniaProperty.Register<FolderPicker, IEnumerable<FolderOption>?>(nameof(ItemsSource));
    public static readonly StyledProperty<FolderOption?> SelectedItemProperty =
        AvaloniaProperty.Register<FolderPicker, FolderOption?>(nameof(SelectedItem), defaultBindingMode: BindingMode.TwoWay);
    public static readonly StyledProperty<Geometry?> RootIconProperty =
        AvaloniaProperty.Register<FolderPicker, Geometry?>(nameof(RootIcon));
    public static readonly StyledProperty<bool> HasFoldersProperty =
        AvaloniaProperty.Register<FolderPicker, bool>(nameof(HasFolders));
    public static readonly StyledProperty<bool> ShowCountsProperty =
        AvaloniaProperty.Register<FolderPicker, bool>(nameof(ShowCounts), true);

    public IEnumerable<FolderOption>? RootOptions { get => GetValue(RootOptionsProperty); set => SetValue(RootOptionsProperty, value); }
    public IEnumerable<FolderOption>? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public FolderOption? SelectedItem { get => GetValue(SelectedItemProperty); set => SetValue(SelectedItemProperty, value); }
    public Geometry? RootIcon { get => GetValue(RootIconProperty); set => SetValue(RootIconProperty, value); }
    public bool HasFolders { get => GetValue(HasFoldersProperty); set => SetValue(HasFoldersProperty, value); }
    public bool ShowCounts { get => GetValue(ShowCountsProperty); set => SetValue(ShowCountsProperty, value); }

    public FolderPicker() => InitializeComponent();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SelectedItemProperty) SyncSelection();
        else if (change.Property == RootOptionsProperty || change.Property == ItemsSourceProperty)
            Dispatcher.UIThread.Post(SyncSelection);
    }

    private void SyncSelection()
    {
        if (RootList is null || FolderList is null) return;
        _syncing = true;
        try
        {
            RootList.SelectedItem = RootOptions?.FirstOrDefault(f => f.Equals(SelectedItem));
            FolderList.SelectedItem = ItemsSource?.FirstOrDefault(f => f.Equals(SelectedItem));
        }
        finally { _syncing = false; }
    }

    private void OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // Both lists form one choice. Clearing the other list must not clear that choice.
        if (_syncing || e.AddedItems.OfType<FolderOption>().FirstOrDefault() is not { } folder) return;
        SetCurrentValue(SelectedItemProperty, folder);
        SyncSelection();
    }
}
