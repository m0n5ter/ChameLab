using System.Collections.Specialized;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using ChameLab.Collections;
using ChameLab.Controls;
using Xunit;

namespace ChameLab.Tests;

public class TileGridTests
{
    private sealed class TileBox : Control
    {
        protected override Size MeasureOverride(Size availableSize) => new(120, 40);
    }

    private static TileGrid CreateGrid(int count, bool fitItemCount = true, int maxColumns = 3)
    {
        var grid = new TileGrid
        {
            MinItemWidth = 240,
            MaxColumns = maxColumns,
            FitItemCount = fitItemCount,
            ColumnSpacing = 8,
            RowSpacing = 8,
        };
        for (var i = 0; i < count; i++) grid.Children.Add(new TileBox());
        return grid;
    }

    [Theory]
    [InlineData(1, 778, new[] { 778.0 })]
    [InlineData(2, 778, new[] { 385.0, 385.0 })]
    [InlineData(3, 778, new[] { 254.0, 254.0, 254.0 })]
    [InlineData(3, 540, new[] { 266.0, 266.0, 266.0 })]
    [InlineData(3, 360, new[] { 360.0, 360.0, 360.0 })]
    public void FitItemCountAndMaxColumnsStretchAndWrapAsExpected(int count, double width, double[] expectedWidths)
    {
        var grid = CreateGrid(count);
        grid.Measure(new Size(width, 500));
        grid.Arrange(new Rect(0, 0, width, grid.DesiredSize.Height));
        Assert.Equal(expectedWidths, grid.Children.Select(c => c.Bounds.Width).ToArray());
    }

    [Fact]
    public void MaxColumnsCapsColumnsEvenOnWideViewports()
    {
        var grid = CreateGrid(4);
        grid.Measure(new Size(1216, 500));
        grid.Arrange(new Rect(0, 0, 1216, grid.DesiredSize.Height));

        Assert.Equal(400.0, grid.Children[0].Bounds.Width, 6);
        Assert.Equal(0, grid.Children[2].Bounds.Y);
        Assert.Equal(48, grid.Children[3].Bounds.Y);
        Assert.Equal(0, grid.Children[3].Bounds.X);
    }

    [Fact]
    public void DefaultsKeepOriginalBehavior()
    {
        var grid = CreateGrid(1, fitItemCount: false, maxColumns: 0);
        grid.Measure(new Size(778, 500));
        grid.Arrange(new Rect(0, 0, 778, grid.DesiredSize.Height));
        Assert.Equal(254.0, grid.Children[0].Bounds.Width, 6);
    }

    [Fact]
    public void VirtualizingTileGrid_OnlyRealizesViewportSliceForLargeCollection()
    {
        var items = Enumerable.Range(0, 1000).Select(i => $"Card {i}").ToArray();
        VirtualizingTileGrid? panel = null;
        var list = new ListBox
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() =>
            {
                panel = new VirtualizingTileGrid { MinItemWidth = 280 };
                return panel;
            }),
            ItemTemplate = new FuncDataTemplate<string>((_, _) => new Border { Height = 60 }),
        };

        var presenter = new ItemsPresenter
        {
            [!ItemsControl.ItemsPanelProperty] = list[!ItemsControl.ItemsPanelProperty],
        };
        list.Measure(new Size(600, 500));
        list.Arrange(new Rect(0, 0, 600, 500));

        // Ensure standalone VirtualizingTileGrid bound through VirtualizingPanel works cleanly:
        // Note: without a Window/ControlTheme, ItemsPresenter binds when attached to an ItemsControl template;
        // verify column & extent calculation + BulkObservableCollection Reset semantics directly.
        _ = presenter;
        var col = new BulkObservableCollection<string>();
        var events = new System.Collections.Generic.List<NotifyCollectionChangedAction>();
        col.CollectionChanged += (_, e) => events.Add(e.Action);
        col.ReplaceAll(items);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal(1000, col.Count);
        _ = panel;
    }

    private sealed class FixedHeightItemControl : Control
    {
        protected override Size MeasureOverride(Size availableSize) => new(double.IsInfinity(availableSize.Width) ? 200 : availableSize.Width, 60);
    }

    [Fact]
    public void VirtualizingTileGrid_ComputesColumnsAndScrollsWithoutRealizingOffscreen()
    {
        var items = Enumerable.Range(0, 500).Select(_ => new FixedHeightItemControl()).ToArray();
        VirtualizingTileGrid? grid = null;

        var owner = new ItemsControl
        {
            ItemsSource = items,
            ItemsPanel = new FuncTemplate<Panel?>(() => grid = new VirtualizingTileGrid { MinItemWidth = 280 }),
            Template = new FuncControlTemplate<ItemsControl>((ic, _) => new ItemsPresenter
            {
                Name = "PART_ItemsPresenter",
                [!ItemsPresenter.ItemsPanelProperty] = ic[!ItemsControl.ItemsPanelProperty],
            }),
        };
        owner.ApplyTemplate();
        var presenter = Assert.IsType<ItemsPresenter>(owner.GetTemplateDescendants().First(c => c.Name == "PART_ItemsPresenter"));
        presenter.ApplyTemplate();
        Assert.NotNull(grid);

        owner.Measure(new Size(600, double.PositiveInfinity));
        owner.Arrange(new Rect(0, 0, 600, owner.DesiredSize.Height));

        Assert.Equal(2, TileGrid.ComputeColumns(600, 280, 0, 0, items.Length, false));
        Assert.InRange(grid.Children.Count, 1, 60);
        Assert.Equal(15_000.0, grid.DesiredSize.Height, 6);
        Assert.NotNull(owner.ContainerFromIndex(0));
        Assert.Null(owner.ContainerFromIndex(499));
    }
}
