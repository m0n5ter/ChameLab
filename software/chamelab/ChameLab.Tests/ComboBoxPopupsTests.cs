using System;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using ChameLab.Behaviors;
using Xunit;

namespace ChameLab.Tests;

public class ComboBoxPopupsTests
{
    private static (ComboBox Combo, Popup Popup, Decorator Outer, Border Frame, ScrollViewer Scroller) CreateComboBox(
        HorizontalAlignment alignment,
        bool wrapInDecorator = true)
    {
        ComboBoxPopups.Register();

        Popup? popup = null;
        Decorator? outer = null;
        Border? frame = null;
        ScrollViewer? scroller = null;

        var combo = new ComboBox
        {
            HorizontalAlignment = alignment,
            Template = new FuncControlTemplate<ComboBox>((_, scope) =>
            {
                scroller = new ScrollViewer { Name = "PART_ScrollViewer" };
                frame = new Border { Name = "PopupBorder", Child = scroller };
                Control popupChild;
                if (wrapInDecorator)
                {
                    outer = new Decorator { Child = frame };
                    popupChild = outer;
                }
                else
                {
                    outer = frame;
                    popupChild = frame;
                }

                popup = new Popup
                {
                    Name = "PART_Popup",
                    Child = popupChild,
                };
                scope.Register("PART_Popup", popup);
                return new Panel { Children = { popup } };
            }),
        };

        combo.ApplyTemplate();
        Assert.NotNull(popup);
        Assert.NotNull(outer);
        Assert.NotNull(frame);
        Assert.NotNull(scroller);
        return (combo, popup, outer, frame, scroller);
    }

    [Fact]
    public void StretchedComboBoxLocksPopupFrameWidthAndFollowsResize()
    {
        var (combo, _, outer, frame, scroller) = CreateComboBox(HorizontalAlignment.Stretch, wrapInDecorator: true);

        combo.Measure(new Size(360, 42));
        combo.Arrange(new Rect(0, 0, 360, 42));

        Assert.Equal(360, frame.Width);
        Assert.Equal(360, frame.MaxWidth);
        Assert.True(double.IsNaN(outer.Width));
        Assert.Equal(ScrollBarVisibility.Disabled, scroller.HorizontalScrollBarVisibility);
        Assert.False(ScrollViewer.GetIsScrollChainingEnabled(scroller));

        combo.Measure(new Size(520, 42));
        combo.Arrange(new Rect(0, 0, 520, 42));

        Assert.Equal(520, frame.Width);
        Assert.Equal(520, frame.MaxWidth);
    }

    [Fact]
    public void NonStretchedComboBoxLeavesPopupWidthUnconstrained()
    {
        var (combo, _, _, frame, scroller) = CreateComboBox(HorizontalAlignment.Left, wrapInDecorator: true);

        combo.Measure(new Size(140, 40));
        combo.Arrange(new Rect(0, 0, 140, 40));

        Assert.True(double.IsNaN(frame.Width));
        Assert.True(double.IsPositiveInfinity(frame.MaxWidth));
        Assert.False(ScrollViewer.GetIsScrollChainingEnabled(scroller));
    }

    [Fact]
    public void SwitchingFromStretchToLeftReleasesPopupWidthLock()
    {
        var (combo, _, _, frame, _) = CreateComboBox(HorizontalAlignment.Stretch, wrapInDecorator: false);

        combo.Measure(new Size(300, 40));
        combo.Arrange(new Rect(0, 0, 300, 40));
        Assert.Equal(300, frame.Width);

        combo.HorizontalAlignment = HorizontalAlignment.Left;
        Assert.True(double.IsNaN(frame.Width));
        Assert.True(double.IsPositiveInfinity(frame.MaxWidth));
    }

    [Fact]
    public void PopupSwallowsScrollEventsBeforeTheyBubbleOut()
    {
        var (_, _, outer, _, scroller) = CreateComboBox(HorizontalAlignment.Stretch, wrapInDecorator: true);

        var scrollArgs = new ScrollGestureEventArgs(1, new Vector(0, 24));
        scroller.RaiseEvent(scrollArgs);
        Assert.True(scrollArgs.Handled);

        var inertiaArgs = (ScrollGestureInertiaStartingEventArgs)RuntimeHelpers.GetUninitializedObject(typeof(ScrollGestureInertiaStartingEventArgs));
        inertiaArgs.RoutedEvent = InputElement.ScrollGestureInertiaStartingEvent;
        scroller.RaiseEvent(inertiaArgs);
        Assert.True(inertiaArgs.Handled);

        var endedArgs = new ScrollGestureEndedEventArgs(1);
        scroller.RaiseEvent(endedArgs);
        Assert.True(endedArgs.Handled);

        var wheelArgs = new PointerWheelEventArgs(
            outer,
            new Pointer(1, PointerType.Mouse, true),
            outer,
            default,
            0,
            new PointerPointProperties(),
            KeyModifiers.None,
            new Vector(0, -1));
        scroller.RaiseEvent(wheelArgs);
        Assert.True(wheelArgs.Handled);

        var scrollChangedArgs = new ScrollChangedEventArgs(default, new Vector(0, 40), default);
        scroller.RaiseEvent(scrollChangedArgs);
        Assert.True(scrollChangedArgs.Handled);

        var bringIntoViewArgs = new RequestBringIntoViewEventArgs
        {
            RoutedEvent = Control.RequestBringIntoViewEvent,
            TargetObject = scroller,
            TargetRect = new Rect(0, 0, 100, 32),
        };
        scroller.RaiseEvent(bringIntoViewArgs);
        Assert.True(bringIntoViewArgs.Handled);
    }
}
