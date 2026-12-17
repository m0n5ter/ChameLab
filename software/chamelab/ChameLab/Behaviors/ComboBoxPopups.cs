using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.GestureRecognizers;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace ChameLab.Behaviors;

/// <summary>
/// Keeps stretched ComboBox popups aligned to the ComboBox width while scrolling, prevents
/// popup scroll gestures from chaining into ancestor ScrollViewers (especially on Android),
/// and closes an open popup if an ancestor ScrollViewer scrolls.
/// </summary>
public static class ComboBoxPopups
{
    private const double ScrollCloseThreshold = 0.5;
    private static readonly ConditionalWeakTable<ComboBox, PopupController> Controllers = new();
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        TemplatedControl.TemplateAppliedEvent.AddClassHandler<ComboBox>(OnTemplateApplied);
    }

    internal static void OnTemplateApplied(ComboBox comboBox, TemplateAppliedEventArgs e)
    {
        if (Controllers.TryGetValue(comboBox, out var existing))
        {
            existing.Dispose();
            Controllers.Remove(comboBox);
        }

        if (e.NameScope.Find<Popup>("PART_Popup") is not { Child: Control popupChild } popup)
            return;

        var scrollViewer = FindLogicalDescendant<ScrollViewer>(popupChild);
        var frame = FindPopupFrame(popupChild, scrollViewer);
        Controllers.Add(comboBox, new PopupController(comboBox, popup, popupChild, frame, scrollViewer));
    }

    private static T? FindLogicalDescendant<T>(ILogical root) where T : class
    {
        if (root is T match) return match;
        foreach (var child in root.LogicalChildren)
        {
            if (FindLogicalDescendant<T>(child) is { } found) return found;
        }
        return null;
    }

    private static Control FindPopupFrame(Control popupChild, ScrollViewer? scrollViewer)
    {
        Border? outerBorder = null;
        for (ILogical? current = scrollViewer; current is not null; current = current.LogicalParent)
        {
            if (current is Border border) outerBorder = border;
            if (ReferenceEquals(current, popupChild)) break;
        }
        return outerBorder ?? popupChild;
    }

    private sealed class PopupController : IDisposable
    {
        private readonly ComboBox _comboBox;
        private readonly Popup _popup;
        private readonly Control _popupChild;
        private readonly Control _frame;
        private readonly ScrollViewer? _scrollViewer;
        private readonly List<ScrollViewer> _ancestorScrollViewers = [];
        private readonly List<(ScrollGestureRecognizer Recognizer, ScrollContentPresenter? Presenter, bool CanH, bool CanV)> _pausedRecognizers = [];
        private bool _widthLocked;
        private bool _disposed;

        public PopupController(
            ComboBox comboBox,
            Popup popup,
            Control popupChild,
            Control frame,
            ScrollViewer? scrollViewer)
        {
            _comboBox = comboBox;
            _popup = popup;
            _popupChild = popupChild;
            _frame = frame;
            _scrollViewer = scrollViewer;

            _scrollViewer?.SetCurrentValue(ScrollViewer.IsScrollChainingEnabledProperty, false);
            _scrollViewer?.Classes.Add("combobox-popup");

            // Stop chained scroll/wheel events and popup item BringIntoView from bubbling into
            // ancestor ScrollViewers. Do not call PreventGestureRecognition() here because in
            // Avalonia it cancels gesture recognition for the popup's own ScrollViewer as well.
            _popupChild.AddHandler(InputElement.ScrollGestureEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popupChild.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popupChild.AddHandler(InputElement.ScrollGestureEndedEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popupChild.AddHandler(InputElement.PointerWheelChangedEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popupChild.AddHandler(ScrollViewer.ScrollChangedEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popupChild.AddHandler(Control.RequestBringIntoViewEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);
            _popup.AddHandler(Control.RequestBringIntoViewEvent, OnPopupScrollEvent, RoutingStrategies.Bubble);

            _popup.Opened += OnPopupOpened;
            _popup.Closed += OnPopupClosed;
            _comboBox.PropertyChanged += OnComboBoxPropertyChanged;
            _comboBox.DetachedFromVisualTree += OnComboBoxDetached;

            UpdatePopupWidth();
            if (_popup.IsOpen) WatchAncestorScrollViewers();
        }

        private static void OnPopupScrollEvent(object? sender, RoutedEventArgs e) =>
            e.Handled = true;

        private void OnPopupOpened(object? sender, EventArgs e)
        {
            UpdatePopupWidth();
            // Wait until the opening layout pass completes so a legitimate BringIntoView scroll
            // for a partially clipped ComboBox does not immediately close its own popup.
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _popup.IsOpen) WatchAncestorScrollViewers();
            }, DispatcherPriority.Loaded);
        }

        private void OnPopupClosed(object? sender, EventArgs e) => UnwatchAncestorScrollViewers();

        private void OnComboBoxDetached(object? sender, VisualTreeAttachmentEventArgs e) => UnwatchAncestorScrollViewers();

        private void OnComboBoxPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == Visual.BoundsProperty)
            {
                if (Math.Abs(e.GetOldValue<Rect>().Width - e.GetNewValue<Rect>().Width) > 0.01)
                    UpdatePopupWidth();
            }
            else if (e.Property == Layoutable.HorizontalAlignmentProperty)
            {
                UpdatePopupWidth();
            }
        }

        private void UpdatePopupWidth()
        {
            if (_comboBox.HorizontalAlignment == HorizontalAlignment.Stretch && _comboBox.Bounds.Width > 0)
            {
                var width = _comboBox.Bounds.Width;
                _frame.SetCurrentValue(Layoutable.WidthProperty, width);
                _frame.SetCurrentValue(Layoutable.MaxWidthProperty, width);
                _scrollViewer?.SetCurrentValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled);
                _widthLocked = true;
            }
            else if (_widthLocked)
            {
                _frame.SetCurrentValue(Layoutable.WidthProperty, double.NaN);
                _frame.SetCurrentValue(Layoutable.MaxWidthProperty, double.PositiveInfinity);
                _scrollViewer?.SetCurrentValue(ScrollViewer.HorizontalScrollBarVisibilityProperty,
                    ScrollViewer.GetHorizontalScrollBarVisibility(_comboBox));
                _widthLocked = false;
            }
        }

        private void WatchAncestorScrollViewers()
        {
            UnwatchAncestorScrollViewers();
            foreach (var scrollViewer in _comboBox.GetVisualAncestors().OfType<ScrollViewer>())
            {
                scrollViewer.ScrollChanged += OnAncestorScrollChanged;
                _ancestorScrollViewers.Add(scrollViewer);
                PauseScrollRecognizers(scrollViewer, scrollViewer.Presenter as ScrollContentPresenter);
            }
        }

        private void PauseScrollRecognizers(ScrollViewer scrollViewer, ScrollContentPresenter? presenter)
        {
            PauseOn(scrollViewer, presenter);
            if (presenter is not null) PauseOn(presenter, presenter);
        }

        private void PauseOn(InputElement target, ScrollContentPresenter? presenter)
        {
            foreach (var recognizer in target.GestureRecognizers.OfType<ScrollGestureRecognizer>())
            {
                var canH = recognizer.CanHorizontallyScroll;
                var canV = recognizer.CanVerticallyScroll;
                if (!canH && !canV) continue;
                _pausedRecognizers.Add((recognizer, presenter, canH, canV));
                recognizer.SetCurrentValue(ScrollGestureRecognizer.CanHorizontallyScrollProperty, false);
                recognizer.SetCurrentValue(ScrollGestureRecognizer.CanVerticallyScrollProperty, false);
            }
        }

        private void UnwatchAncestorScrollViewers()
        {
            foreach (var scrollViewer in _ancestorScrollViewers)
                scrollViewer.ScrollChanged -= OnAncestorScrollChanged;
            _ancestorScrollViewers.Clear();

            foreach (var (recognizer, presenter, canH, canV) in _pausedRecognizers)
            {
                recognizer.SetCurrentValue(ScrollGestureRecognizer.CanHorizontallyScrollProperty,
                    presenter?.CanHorizontallyScroll ?? canH);
                recognizer.SetCurrentValue(ScrollGestureRecognizer.CanVerticallyScrollProperty,
                    presenter?.CanVerticallyScroll ?? canV);
            }
            _pausedRecognizers.Clear();
        }

        private void OnAncestorScrollChanged(object? sender, ScrollChangedEventArgs e)
        {
            if (!_popup.IsOpen || !ReferenceEquals(e.Source, sender)) return;
            if (Math.Abs(e.OffsetDelta.X) > ScrollCloseThreshold || Math.Abs(e.OffsetDelta.Y) > ScrollCloseThreshold)
                _comboBox.SetCurrentValue(ComboBox.IsDropDownOpenProperty, false);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            UnwatchAncestorScrollViewers();
            _popupChild.RemoveHandler(InputElement.ScrollGestureEvent, OnPopupScrollEvent);
            _popupChild.RemoveHandler(InputElement.ScrollGestureInertiaStartingEvent, OnPopupScrollEvent);
            _popupChild.RemoveHandler(InputElement.ScrollGestureEndedEvent, OnPopupScrollEvent);
            _popupChild.RemoveHandler(InputElement.PointerWheelChangedEvent, OnPopupScrollEvent);
            _popupChild.RemoveHandler(ScrollViewer.ScrollChangedEvent, OnPopupScrollEvent);
            _popupChild.RemoveHandler(Control.RequestBringIntoViewEvent, OnPopupScrollEvent);
            _popup.RemoveHandler(Control.RequestBringIntoViewEvent, OnPopupScrollEvent);
            _popup.Opened -= OnPopupOpened;
            _popup.Closed -= OnPopupClosed;
            _comboBox.PropertyChanged -= OnComboBoxPropertyChanged;
            _comboBox.DetachedFromVisualTree -= OnComboBoxDetached;
        }
    }
}
