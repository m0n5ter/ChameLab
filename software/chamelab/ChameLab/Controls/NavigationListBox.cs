using System;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace ChameLab.Controls;

/// <summary>Invokes a navigation item even when it is already selected.</summary>
public sealed class NavigationListBox : ListBox
{
    public static readonly StyledProperty<ICommand?> InvokeCommandProperty =
        AvaloniaProperty.Register<NavigationListBox, ICommand?>(nameof(InvokeCommand));

    public ICommand? InvokeCommand
    {
        get => GetValue(InvokeCommandProperty);
        set => SetValue(InvokeCommandProperty, value);
    }

    protected override Type StyleKeyOverride => typeof(ListBox);

    public override bool UpdateSelectionFromEvent(Control container, RoutedEventArgs eventArgs)
    {
        var index = IndexFromContainer(container);
        if (eventArgs.Handled || index < 0) return false;
        var invoke = eventArgs switch
        {
            PointerEventArgs pointer => pointer.Properties.PointerUpdateKind is
                PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased
                && ShouldTriggerSelection(container, pointer),
            KeyEventArgs key => ShouldTriggerSelection(container, key),
            _ => false,
        };
        if (!invoke) return false;

        var item = Items[index];
        if (InvokeCommand?.CanExecute(item) == true) InvokeCommand.Execute(item);
        if (eventArgs is PointerEventArgs) container.PerformFeedback(FeedbackAction.Click);
        eventArgs.Handled = true;
        return true;
    }
}
