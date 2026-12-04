using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using ChameLab.ViewModels;

namespace ChameLab.Views;

public partial class ChameleonView : UserControl
{
    private Button? _heldSlot;
    private Button? _pressedSlot;
    private IPointer? _holdPointer;
    private Point _pressPosition;
    private readonly DispatcherTimer _holdTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };

    public ChameleonView()
    {
        InitializeComponent();
        // Listen before Button handles/captures the pointer, so holds work with touch and mouse.
        AddHandler(PointerPressedEvent, OnSlotPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnSlotPointerMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, (_, _) => CancelHold(), RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, (_, _) => _heldSlot = null, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => CancelHold();
        _holdTimer.Tick += (_, _) => OpenHeldSlot();
    }

    private void OnSlotPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        CancelHold();
        _heldSlot = null;
        if (e.Pointer.Type != PointerType.Touch && !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var button = e.Source is Visual source
            ? source.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("slot"))
            : null;
        if (button?.DataContext is not SlotItemViewModel) return;
        _pressedSlot = button;
        _holdPointer = e.Pointer;
        _pressPosition = e.GetPosition(this);
        _holdTimer.Start();
    }

    private void OnSlotPointerMoved(object? sender, PointerEventArgs e)
    {
        if (!ReferenceEquals(e.Pointer, _holdPointer)) return;
        var delta = e.GetPosition(this) - _pressPosition;
        if (delta.X * delta.X + delta.Y * delta.Y > 64) CancelHold();
    }

    private void OnSlotCaptureLost(object? sender, PointerCaptureLostEventArgs e) => CancelHold();

    private void CancelHold()
    {
        _holdTimer.Stop();
        _pressedSlot = null;
        _holdPointer = null;
    }

    private void OnSlotClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: SlotItemViewModel slot } button
            || DataContext is not ChameleonViewModel vm) return;
        // Releasing a held button must not also activate it after opening the editor.
        if (!ReferenceEquals(_heldSlot, button) && vm.SelectSlotCommand.CanExecute(slot))
            vm.SelectSlotCommand.Execute(slot);
        _heldSlot = null;
        e.Handled = true;
    }

    private void OpenHeldSlot()
    {
        var button = _pressedSlot;
        CancelHold();
        if (button is not { IsEffectivelyVisible: true, IsEffectivelyEnabled: true, DataContext: SlotItemViewModel slot }
            || DataContext is not ChameleonViewModel vm
            || !vm.EditSlotCommand.CanExecute(slot)) return;
        _heldSlot = button;
        vm.EditSlotCommand.Execute(slot);
    }
}
