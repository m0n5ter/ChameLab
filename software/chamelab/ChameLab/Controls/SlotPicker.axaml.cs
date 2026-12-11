using System.Collections.Generic;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

/// <summary>The existing two-column slot target picker shared by card loading, capture, and plugins.</summary>
public partial class SlotPicker : UserControl
{
    public static readonly StyledProperty<IEnumerable<SlotTargetViewModel>?> ItemsSourceProperty =
        AvaloniaProperty.Register<SlotPicker, IEnumerable<SlotTargetViewModel>?>(nameof(ItemsSource));
    public static readonly StyledProperty<ICommand?> SelectCommandProperty =
        AvaloniaProperty.Register<SlotPicker, ICommand?>(nameof(SelectCommand));
    public IEnumerable<SlotTargetViewModel>? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public ICommand? SelectCommand { get => GetValue(SelectCommandProperty); set => SetValue(SelectCommandProperty, value); }
    public SlotPicker() => InitializeComponent();
}
