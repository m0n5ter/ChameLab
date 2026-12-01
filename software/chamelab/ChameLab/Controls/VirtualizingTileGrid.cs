using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Generators;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace ChameLab.Controls;

/// <summary>
/// Virtualized responsive multi-column grid panel for <see cref="ItemsControl"/> / <see cref="ListBox"/>.
/// Only containers overlapping the active viewport (plus a small buffer) are realized and measured,
/// while returning the full grid extent so outer or inner <see cref="ScrollViewer"/> instances scroll smoothly.
/// </summary>
public class VirtualizingTileGrid : VirtualizingPanel
{
    private const double DefaultEstimatedRowHeight = 64;

    private static readonly AttachedProperty<object?> RecycleKeyProperty =
        AvaloniaProperty.RegisterAttached<VirtualizingTileGrid, Control, object?>("RecycleKey");

    private static readonly object ItemIsItsOwnContainer = new();

    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<VirtualizingTileGrid, double>(nameof(MinItemWidth), 300);

    public static readonly StyledProperty<double> ColumnSpacingProperty =
        AvaloniaProperty.Register<VirtualizingTileGrid, double>(nameof(ColumnSpacing));

    public static readonly StyledProperty<double> RowSpacingProperty =
        AvaloniaProperty.Register<VirtualizingTileGrid, double>(nameof(RowSpacing));

    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<VirtualizingTileGrid, int>(nameof(MaxColumns));

    private readonly Dictionary<int, Control> _realized = new();
    private readonly List<int> _recycleBuffer = new();
    private Dictionary<object, Stack<Control>>? _recyclePool;

    private Rect _viewport;
    private bool _hasViewport;
    private int _realizedFirstRow = -1;
    private int _realizedLastRow = -1;
    private int _realizedColumns = 1;
    private double _realizedItemWidth;
    private double _measuredRowHeight;
    private double _lastViewportWidth;

    private Control? _focusedElement;
    private int _focusedIndex = -1;
    private Control? _scrollToElement;
    private int _scrollToIndex = -1;

    static VirtualizingTileGrid()
    {
        AffectsMeasure<VirtualizingTileGrid>(MinItemWidthProperty, ColumnSpacingProperty, RowSpacingProperty, MaxColumnsProperty);
    }

    public VirtualizingTileGrid()
    {
        EffectiveViewportChanged += OnEffectiveViewportChanged;
    }

    public double MinItemWidth
    {
        get => GetValue(MinItemWidthProperty);
        set => SetValue(MinItemWidthProperty, value);
    }

    public double ColumnSpacing
    {
        get => GetValue(ColumnSpacingProperty);
        set => SetValue(ColumnSpacingProperty, value);
    }

    public double RowSpacing
    {
        get => GetValue(RowSpacingProperty);
        set => SetValue(RowSpacingProperty, value);
    }

    /// <summary>Maximum number of columns when > 0; 0 means unlimited.</summary>
    public int MaxColumns
    {
        get => GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    private void OnEffectiveViewportChanged(object? sender, EffectiveViewportChangedEventArgs e)
    {
        var vp = e.EffectiveViewport;
        if (Bounds.Height > 0 && !double.IsInfinity(vp.Height))
        {
            var top = Math.Max(0, vp.Top);
            var bottom = Math.Min(Bounds.Height, vp.Bottom);
            vp = new Rect(vp.X, top, vp.Width, Math.Max(0, bottom - top));
        }

        var hadViewport = _hasViewport;
        _viewport = vp;
        _hasViewport = true;

        if (!hadViewport || Math.Abs(vp.Width - _lastViewportWidth) > 0.5)
        {
            _lastViewportWidth = vp.Width;
            InvalidateMeasure();
            return;
        }

        if (_measuredRowHeight <= 0 || double.IsInfinity(vp.Height))
        {
            InvalidateMeasure();
            return;
        }

        var totalRows = (Items.Count + _realizedColumns - 1) / Math.Max(1, _realizedColumns);
        if (totalRows == 0) return;

        var stride = Math.Max(1, _measuredRowHeight + RowSpacing);
        var visFirstRow = Math.Clamp((int)Math.Floor(Math.Max(0, vp.Top) / stride), 0, totalRows - 1);
        var visLastRow = Math.Clamp((int)Math.Ceiling(Math.Max(0, vp.Bottom) / stride), 0, totalRows - 1);

        if (visFirstRow < _realizedFirstRow || visLastRow > _realizedLastRow)
            InvalidateMeasure();
    }

    private (double Top, double Bottom) GetExtendedViewportRange(double fallbackHeight)
    {
        var hostHeight = FindBoundedScrollViewportHeight();
        double viewTop;
        double viewBottom;

        if (_hasViewport && !double.IsInfinity(_viewport.Height) && _viewport.Height > 0)
        {
            viewTop = Math.Max(0, _viewport.Top);
            viewBottom = hostHeight > 0 ? Math.Min(_viewport.Bottom, viewTop + hostHeight) : _viewport.Bottom;
        }
        else
        {
            viewTop = 0;
            viewBottom = hostHeight > 0 ? hostHeight : fallbackHeight;
        }

        var viewHeight = Math.Max(200, viewBottom - viewTop);
        var buffer = viewHeight * 0.5;
        return (Math.Max(0, viewTop - buffer), viewBottom + buffer);
    }

    private double FindBoundedScrollViewportHeight()
    {
        // CardList/DictList sit inside an outer ScrollViewer + StackPanel, so ListBox's own
        // PART_ScrollViewer expands to the full extent; pick the tightest bounded ScrollViewer.
        var minHeight = double.PositiveInfinity;
        for (Visual? cur = this.GetVisualParent(); cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is ScrollViewer sv && sv.Viewport.Height > 0 && !double.IsInfinity(sv.Viewport.Height))
                minHeight = Math.Min(minHeight, sv.Viewport.Height);
        }
        return double.IsInfinity(minHeight) ? 0 : minHeight;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var items = Items;
        if (items.Count == 0)
        {
            RecycleAll();
            _realizedFirstRow = -1;
            _realizedLastRow = -1;
            _measuredRowHeight = 0;
            return default;
        }

        var columns = TileGrid.ComputeColumns(availableSize.Width, MinItemWidth, ColumnSpacing, MaxColumns, items.Count, fitItemCount: false);
        var itemW = double.IsInfinity(availableSize.Width)
            ? double.PositiveInfinity
            : TileGrid.ComputeItemWidth(availableSize.Width, columns, ColumnSpacing);

        if (columns != _realizedColumns || Math.Abs(itemW - _realizedItemWidth) > 0.5)
        {
            _measuredRowHeight = 0;
        }

        var (extTop, extBottom) = GetExtendedViewportRange(900);
        var totalRows = (items.Count + columns - 1) / columns;

        var estRowH = _measuredRowHeight > 0 ? _measuredRowHeight : DefaultEstimatedRowHeight;
        var (firstRow, lastRow) = ComputeRowRange(extTop, extBottom, estRowH, totalRows);
        var firstIdx = firstRow * columns;
        var lastIdx = Math.Min(items.Count - 1, (lastRow + 1) * columns - 1);

        RecycleOutsideRange(firstIdx, lastIdx);

        var childConstraint = new Size(itemW, double.PositiveInfinity);
        double maxDesiredW = 0;
        var rowH = _measuredRowHeight;

        MeasureRange(items, firstIdx, lastIdx, childConstraint, ref rowH, ref maxDesiredW);

        // If our initial estimate was taller than the actual items, more rows fit into the viewport: realize them now.
        if (rowH > 0)
        {
            var (refinedFirst, refinedLast) = ComputeRowRange(extTop, extBottom, rowH, totalRows);
            var rFirstIdx = refinedFirst * columns;
            var rLastIdx = Math.Min(items.Count - 1, (refinedLast + 1) * columns - 1);
            if (rFirstIdx < firstIdx || rLastIdx > lastIdx)
            {
                if (rFirstIdx < firstIdx)
                    MeasureRange(items, rFirstIdx, firstIdx - 1, childConstraint, ref rowH, ref maxDesiredW);
                if (rLastIdx > lastIdx)
                    MeasureRange(items, lastIdx + 1, rLastIdx, childConstraint, ref rowH, ref maxDesiredW);
                firstRow = Math.Min(firstRow, refinedFirst);
                lastRow = Math.Max(lastRow, refinedLast);
            }
        }

        if (rowH <= 0) rowH = DefaultEstimatedRowHeight;
        _measuredRowHeight = rowH;
        _realizedFirstRow = firstRow;
        _realizedLastRow = lastRow;
        _realizedColumns = columns;
        _realizedItemWidth = itemW;

        _focusedElement?.Measure(childConstraint);
        _scrollToElement?.Measure(childConstraint);

        var totalHeight = totalRows == 0 ? 0 : totalRows * rowH + (totalRows - 1) * RowSpacing;
        var totalWidth = double.IsInfinity(availableSize.Width) ? maxDesiredW : availableSize.Width;
        return new Size(totalWidth, totalHeight);
    }

    private (int FirstRow, int LastRow) ComputeRowRange(double top, double bottom, double rowHeight, int totalRows)
    {
        if (totalRows <= 0) return (0, -1);
        var stride = Math.Max(1, rowHeight + RowSpacing);
        var first = Math.Clamp((int)Math.Floor(top / stride), 0, totalRows - 1);
        var last = Math.Clamp((int)Math.Ceiling(bottom / stride), 0, totalRows - 1);
        return (first, Math.Max(first, last));
    }

    private void MeasureRange(
        IReadOnlyList<object?> items,
        int startIndex,
        int endIndex,
        Size constraint,
        ref double rowHeight,
        ref double maxDesiredWidth)
    {
        for (var i = startIndex; i <= endIndex; i++)
        {
            var el = GetOrCreateElement(items, i);
            el.Measure(constraint);
            if (el.DesiredSize.Height > rowHeight) rowHeight = el.DesiredSize.Height;
            if (el.DesiredSize.Width > maxDesiredWidth) maxDesiredWidth = el.DesiredSize.Width;
        }
    }

    private void RecycleOutsideRange(int firstIdx, int lastIdx)
    {
        _recycleBuffer.Clear();
        foreach (var (idx, el) in _realized)
        {
            if (idx >= firstIdx && idx <= lastIdx) continue;
            // Keep an actively dragged or scrolled-to container alive so pointer capture and layout pass succeed.
            if (idx == _scrollToIndex || el.Classes.Contains("dragging")) continue;
            _recycleBuffer.Add(idx);
        }

        foreach (var idx in _recycleBuffer)
        {
            if (_realized.Remove(idx, out var el))
                RecycleElement(el, idx);
        }
    }

    private void RecycleAll()
    {
        _recycleBuffer.Clear();
        _recycleBuffer.AddRange(_realized.Keys);
        foreach (var idx in _recycleBuffer)
        {
            if (_realized.Remove(idx, out var el))
                RecycleElementOnRemove(el);
        }

        if (_focusedElement is not null)
        {
            RecycleElementOnRemove(_focusedElement);
            _focusedElement = null;
            _focusedIndex = -1;
        }

        if (_scrollToElement is not null)
        {
            RecycleElementOnRemove(_scrollToElement);
            _scrollToElement = null;
            _scrollToIndex = -1;
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var itemsCount = Items.Count;
        if (itemsCount == 0) return finalSize;

        var columns = TileGrid.ComputeColumns(finalSize.Width, MinItemWidth, ColumnSpacing, MaxColumns, itemsCount, fitItemCount: false);
        var itemW = TileGrid.ComputeItemWidth(finalSize.Width, columns, ColumnSpacing);
        var rowH = _measuredRowHeight > 0 ? _measuredRowHeight : DefaultEstimatedRowHeight;

        foreach (var (idx, el) in _realized)
            ArrangeElementAt(el, idx, columns, itemW, rowH);

        if (_focusedElement is not null && _focusedIndex >= 0 && !_realized.ContainsKey(_focusedIndex))
            ArrangeElementAt(_focusedElement, _focusedIndex, columns, itemW, rowH);

        if (_scrollToElement is not null && _scrollToIndex >= 0 && !_realized.ContainsKey(_scrollToIndex))
            ArrangeElementAt(_scrollToElement, _scrollToIndex, columns, itemW, rowH);

        return finalSize;
    }

    private void ArrangeElementAt(Control el, int index, int columns, double itemW, double rowH)
    {
        var row = index / columns;
        var col = index % columns;
        var x = col * (itemW + ColumnSpacing);
        var y = row * (rowH + RowSpacing);
        el.Arrange(new Rect(x, y, itemW, rowH));
    }

    private Control GetOrCreateElement(IReadOnlyList<object?> items, int index)
    {
        if (_realized.TryGetValue(index, out var existing))
            return existing;

        Control? reused = null;
        if (_focusedIndex == index && _focusedElement is not null)
        {
            reused = _focusedElement;
            _focusedElement = null;
            _focusedIndex = -1;
        }
        else if (_scrollToIndex == index && _scrollToElement is not null)
        {
            reused = _scrollToElement;
            _scrollToElement = null;
            _scrollToIndex = -1;
        }

        if (reused is not null)
        {
            reused.SetCurrentValue(IsVisibleProperty, true);
            _realized[index] = reused;
            return reused;
        }

        var item = items[index];
        var generator = ItemContainerGenerator!;
        Control control;
        if (generator.NeedsContainer(item, index, out var recycleKey))
            control = GetRecycledElement(item, index, recycleKey) ?? CreateElement(item, index, recycleKey);
        else
            control = GetItemAsOwnContainer(item, index);

        _realized[index] = control;
        return control;
    }

    private Control GetItemAsOwnContainer(object? item, int index)
    {
        var control = (Control)item!;
        var generator = ItemContainerGenerator!;
        if (!control.IsSet(RecycleKeyProperty))
        {
            generator.PrepareItemContainer(control, control, index);
            AddInternalChild(control);
            control.SetValue(RecycleKeyProperty, ItemIsItsOwnContainer);
            generator.ItemContainerPrepared(control, item, index);
        }
        control.SetCurrentValue(IsVisibleProperty, true);
        return control;
    }

    private Control? GetRecycledElement(object? item, int index, object? recycleKey)
    {
        if (recycleKey is null || _recyclePool is null || !_recyclePool.TryGetValue(recycleKey, out var stack) || stack.Count == 0)
            return null;

        var control = stack.Pop();
        control.SetCurrentValue(IsVisibleProperty, true);
        var generator = ItemContainerGenerator!;
        generator.PrepareItemContainer(control, item, index);
        AddInternalChild(control);
        generator.ItemContainerPrepared(control, item, index);
        return control;
    }

    private Control CreateElement(object? item, int index, object? recycleKey)
    {
        var generator = ItemContainerGenerator!;
        var control = generator.CreateContainer(item, index, recycleKey);
        control.SetValue(RecycleKeyProperty, recycleKey);
        generator.PrepareItemContainer(control, item, index);
        AddInternalChild(control);
        generator.ItemContainerPrepared(control, item, index);
        return control;
    }

    private void RecycleElement(Control element, int index)
    {
        var key = element.GetValue(RecycleKeyProperty);
        if (key is null)
        {
            ItemContainerGenerator?.ClearItemContainer(element);
            RemoveInternalChild(element);
            return;
        }

        if (ReferenceEquals(key, ItemIsItsOwnContainer))
        {
            element.SetCurrentValue(IsVisibleProperty, false);
            return;
        }

        if (ItemsControl is { } ic && KeyboardNavigation.GetTabOnceActiveElement(ic) == element)
        {
            _focusedElement = element;
            _focusedIndex = index;
            return;
        }

        RecycleElementOnRemove(element);
    }

    private void RecycleElementOnRemove(Control element)
    {
        var key = element.GetValue(RecycleKeyProperty);
        if (key is null)
        {
            ItemContainerGenerator?.ClearItemContainer(element);
            RemoveInternalChild(element);
            return;
        }

        if (ReferenceEquals(key, ItemIsItsOwnContainer))
        {
            RemoveInternalChild(element);
            return;
        }

        ItemContainerGenerator?.ClearItemContainer(element);
        _recyclePool ??= new Dictionary<object, Stack<Control>>();
        if (!_recyclePool.TryGetValue(key, out var stack))
            _recyclePool[key] = stack = new Stack<Control>();
        stack.Push(element);
        element.SetCurrentValue(IsVisibleProperty, false);
        RemoveInternalChild(element);
    }

    protected override void OnItemsChanged(IReadOnlyList<object?> items, NotifyCollectionChangedEventArgs e)
    {
        base.OnItemsChanged(items, e);
        var generator = ItemContainerGenerator;

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is not null:
                ShiftIndices(e.NewStartingIndex, e.NewItems.Count, generator);
                break;

            case NotifyCollectionChangedAction.Remove when e.OldItems is not null:
                RemoveRangeFromRealized(e.OldStartingIndex, e.OldItems.Count, generator);
                break;

            case NotifyCollectionChangedAction.Replace when e.OldItems is not null:
                for (var i = 0; i < e.OldItems.Count; i++)
                {
                    var idx = e.OldStartingIndex + i;
                    if (_realized.Remove(idx, out var el))
                        RecycleElementOnRemove(el);
                    if (_focusedIndex == idx && _focusedElement is not null)
                    {
                        RecycleElementOnRemove(_focusedElement);
                        _focusedElement = null;
                        _focusedIndex = -1;
                    }
                }
                break;

            case NotifyCollectionChangedAction.Move when e.OldItems is not null && e.OldStartingIndex >= 0:
            {
                var count = e.OldItems.Count;
                var moved = new List<(int Offset, Control Element)>();
                for (var i = 0; i < count; i++)
                {
                    var idx = e.OldStartingIndex + i;
                    if (_realized.Remove(idx, out var el))
                        moved.Add((i, el));
                }

                RemoveRangeFromRealized(e.OldStartingIndex, count, generator, recycleRemoved: false);
                var insertAt = e.NewStartingIndex > e.OldStartingIndex ? e.NewStartingIndex - count + 1 : e.NewStartingIndex;
                ShiftIndices(insertAt, count, generator);

                foreach (var (offset, el) in moved)
                {
                    var targetIdx = insertAt + offset;
                    _realized[targetIdx] = el;
                    generator?.ItemContainerIndexChanged(el, e.OldStartingIndex + offset, targetIdx);
                }
                break;
            }

            default:
                RecycleAll();
                _realizedFirstRow = -1;
                _realizedLastRow = -1;
                break;
        }

        InvalidateMeasure();
    }

    private void ShiftIndices(int startIndex, int delta, ItemContainerGenerator? generator)
    {
        if (delta == 0) return;
        var entries = _realized.ToList();
        _realized.Clear();
        foreach (var (idx, el) in entries)
        {
            if (idx >= startIndex)
            {
                var newIdx = idx + delta;
                _realized[newIdx] = el;
                generator?.ItemContainerIndexChanged(el, idx, newIdx);
            }
            else
            {
                _realized[idx] = el;
            }
        }

        if (_focusedElement is not null && _focusedIndex >= startIndex)
        {
            var oldFocused = _focusedIndex;
            _focusedIndex += delta;
            generator?.ItemContainerIndexChanged(_focusedElement, oldFocused, _focusedIndex);
        }

        if (_scrollToElement is not null && _scrollToIndex >= startIndex)
            _scrollToIndex += delta;
    }

    private void RemoveRangeFromRealized(int startIndex, int count, ItemContainerGenerator? generator, bool recycleRemoved = true)
    {
        var end = startIndex + count;
        var entries = _realized.ToList();
        _realized.Clear();
        foreach (var (idx, el) in entries)
        {
            if (idx >= startIndex && idx < end)
            {
                if (recycleRemoved) RecycleElementOnRemove(el);
            }
            else if (idx >= end)
            {
                var newIdx = idx - count;
                _realized[newIdx] = el;
                generator?.ItemContainerIndexChanged(el, idx, newIdx);
            }
            else
            {
                _realized[idx] = el;
            }
        }

        if (recycleRemoved && _focusedElement is not null)
        {
            if (_focusedIndex >= startIndex && _focusedIndex < end)
            {
                RecycleElementOnRemove(_focusedElement);
                _focusedElement = null;
                _focusedIndex = -1;
            }
            else if (_focusedIndex >= end)
            {
                var oldFocused = _focusedIndex;
                _focusedIndex -= count;
                generator?.ItemContainerIndexChanged(_focusedElement, oldFocused, _focusedIndex);
            }
        }

        if (_scrollToElement is not null)
        {
            if (_scrollToIndex >= startIndex && _scrollToIndex < end)
            {
                if (recycleRemoved) RecycleElementOnRemove(_scrollToElement);
                _scrollToElement = null;
                _scrollToIndex = -1;
            }
            else if (_scrollToIndex >= end)
            {
                _scrollToIndex -= count;
            }
        }
    }

    protected override Control? ContainerFromIndex(int index)
    {
        if (index < 0) return null;
        if (_realized.TryGetValue(index, out var el)) return el;
        if (_focusedIndex == index) return _focusedElement;
        if (_scrollToIndex == index) return _scrollToElement;
        return null;
    }

    protected override int IndexFromContainer(Control container)
    {
        foreach (var (idx, el) in _realized)
            if (ReferenceEquals(el, container)) return idx;
        if (ReferenceEquals(_focusedElement, container)) return _focusedIndex;
        if (ReferenceEquals(_scrollToElement, container)) return _scrollToIndex;
        return -1;
    }

    protected override IEnumerable<Control>? GetRealizedContainers() => _realized.Values;

    protected override Control? ScrollIntoView(int index)
    {
        var items = Items;
        if (index < 0 || index >= items.Count || !IsEffectivelyVisible)
            return null;

        if (ContainerFromIndex(index) is { } existing && existing.Bounds.Width > 0 && existing.Bounds.Height > 0)
        {
            existing.BringIntoView();
            return existing;
        }

        var width = Bounds.Width > 0 ? Bounds.Width : Math.Max(MinItemWidth, FindBoundedScrollViewportWidth());
        var columns = TileGrid.ComputeColumns(width, MinItemWidth, ColumnSpacing, MaxColumns, items.Count, fitItemCount: false);
        var itemW = TileGrid.ComputeItemWidth(width, columns, ColumnSpacing);
        var rowH = _measuredRowHeight > 0 ? _measuredRowHeight : DefaultEstimatedRowHeight;

        var el = GetOrCreateElement(items, index);
        el.Measure(new Size(itemW, double.PositiveInfinity));
        if (el.DesiredSize.Height > rowH) rowH = el.DesiredSize.Height;

        ArrangeElementAt(el, index, columns, itemW, rowH);
        _scrollToElement = el;
        _scrollToIndex = index;

        el.BringIntoView();
        (TopLevel.GetTopLevel(this) as Layoutable ?? ItemsControl)?.UpdateLayout();

        if (!_realized.ContainsKey(index))
        {
            InvalidateMeasure();
            (TopLevel.GetTopLevel(this) as Layoutable ?? ItemsControl)?.UpdateLayout();
        }

        if (ReferenceEquals(_scrollToElement, el))
        {
            _scrollToElement = null;
            _scrollToIndex = -1;
        }
        return ContainerFromIndex(index);
    }

    private double FindBoundedScrollViewportWidth()
    {
        for (Visual? cur = this.GetVisualParent(); cur is not null; cur = cur.GetVisualParent())
        {
            if (cur is ScrollViewer sv && sv.Viewport.Width > 0 && !double.IsInfinity(sv.Viewport.Width))
                return sv.Viewport.Width;
        }
        return MinItemWidth;
    }

    protected override IInputElement? GetControl(NavigationDirection direction, IInputElement? from, bool wrap)
    {
        var count = Items.Count;
        var fromControl = from as Control;
        if (count == 0 || (fromControl is null && direction is not (NavigationDirection.First or NavigationDirection.Last)))
            return null;

        var fromIdx = fromControl is not null ? IndexFromContainer(fromControl) : -1;
        var cols = Math.Max(1, _realizedColumns);
        var target = fromIdx;

        switch (direction)
        {
            case NavigationDirection.First:
                target = 0;
                break;
            case NavigationDirection.Last:
                target = count - 1;
                break;
            case NavigationDirection.Next:
            case NavigationDirection.Right:
                target = fromIdx + 1;
                break;
            case NavigationDirection.Previous:
            case NavigationDirection.Left:
                target = fromIdx - 1;
                break;
            case NavigationDirection.Down:
                target = fromIdx + cols;
                break;
            case NavigationDirection.Up:
                target = fromIdx - cols;
                break;
            case NavigationDirection.PageDown:
                target = Math.Min(count - 1, fromIdx + cols * Math.Max(1, _realizedLastRow - _realizedFirstRow));
                break;
            case NavigationDirection.PageUp:
                target = Math.Max(0, fromIdx - cols * Math.Max(1, _realizedLastRow - _realizedFirstRow));
                break;
            default:
                return null;
        }

        if (wrap)
        {
            if (target < 0) target = count - 1;
            else if (target >= count) target = 0;
        }
        else if (target < 0 || target >= count)
        {
            return null;
        }

        return ContainerFromIndex(target) ?? ScrollIntoView(target);
    }
}
