using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ChameLab.Controls;
using Xunit;

namespace ChameLab.Tests;

public class AppBarGridTests
{
    private sealed class Detail(double fullWidth, double compactWidth, string step) : Control
    {
        protected override Size MeasureOverride(Size availableSize) =>
            new(this.FindAncestorOfType<AppBarGrid>() is { } bar && bar.Classes.Contains(step)
                ? compactWidth
                : fullWidth, 40);
    }

    private sealed class FixedBox(double width, double height = 16) : Control
    {
        protected override Size MeasureOverride(Size availableSize) => new(width, height);
    }

    private sealed class MeasuredButton : Button
    {
        public MeasuredButton(Control content)
        {
            Content = content;
            ContentPresenter? presenter = null;
            Template = new FuncControlTemplate<Button>((control, scope) =>
            {
                presenter = new ContentPresenter
                {
                    Name = "PART_ContentPresenter",
                    [!ContentPresenter.ContentProperty] = control[!ContentProperty]
                };
                scope.Register(presenter.Name, presenter);
                return presenter;
            });
            ApplyTemplate();
            presenter?.UpdateChild();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var content = (Control)Content!;
            content.Measure(Size.Infinity);
            return new Size(
                content.DesiredSize.Width + Padding.Left + Padding.Right,
                content.DesiredSize.Height + Padding.Top + Padding.Bottom);
        }
    }

    private sealed class MeasuredMeter : ProgressBar
    {
        protected override Size MeasureOverride(Size availableSize) =>
            new(double.IsNaN(Width) ? 0 : Width, 7);
    }

    [Fact]
    public void CollapsesOnlyAsNeededAndScalesHorizontallyAsLastResort()
    {
        var bar = new AppBarGrid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,Auto") };
        Control[] children =
        [
            new Detail(160, 160, ""),
            new Detail(100, 36, "hide-disconnect-label"),
            new Detail(70, 28, "hide-connection-label"),
            new Detail(60, 60, "")
        ];
        for (var i = 0; i < children.Length; i++)
        {
            Grid.SetColumn(children[i], i);
            bar.Children.Add(children[i]);
        }

        bar.Measure(new Size(750, 100));
        bar.Arrange(new Rect(0, 0, 750, 40));
        Assert.Empty(bar.Classes);
        Assert.Null(bar.RenderTransform);

        bar.Measure(new Size(360, 100));
        bar.Arrange(new Rect(0, 0, 360, 40));
        Assert.Equal(new[] { "hide-disconnect-label" }, bar.Classes);
        Assert.Null(bar.RenderTransform);

        bar.Measure(new Size(300, 100));
        bar.Arrange(new Rect(0, 0, 300, 40));
        Assert.Contains("hide-connection-label", bar.Classes);
        Assert.Null(bar.RenderTransform);

        // Minimum unscaled width is 160 + 36 + 28 + 60 = 284; narrower width scales horizontally instead of hiding details.
        bar.Measure(new Size(250, 100));
        bar.Arrange(new Rect(0, 0, 250, 40));
        Assert.Equal(250, bar.DesiredSize.Width, 3);
        var scale = Assert.IsType<ScaleTransform>(bar.RenderTransform);
        Assert.Equal(250.0 / 284.0, scale.ScaleX, 4);

        bar.Measure(new Size(750, 100));
        bar.Arrange(new Rect(0, 0, 750, 40));
        Assert.Empty(bar.Classes);
        Assert.Null(bar.RenderTransform);
        Assert.Equal(390, bar.DesiredSize.Width);
    }

    [Fact]
    public void SmoothlyNarrowsMetersThenScalesHorizontallyWithoutHidingLogoOrCompressingSpacings()
    {
        var menu = new Button { Classes = { "header-menu" }, Width = 36, Height = 36, Margin = new Thickness(0, 0, 6, 0) };
        var logo = new FixedBox(31, 32);
        var brandTitle = new StackPanel
        {
            Classes = { "header-brand-title" },
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Children = { new FixedBox(80, 20) }
        };
        var brandButton = new MeasuredButton(brandTitle) { Classes = { "brand" }, Padding = new Thickness(4, 0) };
        var brand = new StackPanel
        {
            Classes = { "header-brand" },
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { logo, brandButton }
        };

        var batteryMeter = new MeasuredMeter { Classes = { "header-resource-meter" } };
        var storageMeter = new MeasuredMeter { Classes = { "header-resource-meter" } };
        var batteryRow = CreateResourceRow(batteryMeter);
        var storageRow = CreateResourceRow(storageMeter);
        var resources = new StackPanel { Children = { batteryRow, storageRow } };
        var connectionLabel = new Detail(110, 0, "hide-connection-label");
        var pill = new Border
        {
            Classes = { "header-pill" },
            Margin = new Thickness(16, 0, 0, 0),
            Padding = new Thickness(10, 4),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { resources, connectionLabel }
            }
        };

        var disconnect = new MeasuredButton(new Detail(100, 36, "hide-disconnect-label"))
        {
            Classes = { "header-disconnect" },
            Margin = new Thickness(8, 0, 0, 0)
        };

        var bar = new AppBarGrid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto,Auto") };
        Grid.SetColumn(menu, 0);
        Grid.SetColumn(brand, 1);
        Grid.SetColumn(pill, 3);
        Grid.SetColumn(disconnect, 4);
        bar.Children.Add(menu);
        bar.Children.Add(brand);
        bar.Children.Add(pill);
        bar.Children.Add(disconnect);

        // Wide layout keeps all labels, untouched spacings and max meter width.
        bar.Measure(new Size(700, 100));
        bar.Arrange(new Rect(0, 0, 700, 40));
        Assert.Empty(bar.Classes);
        Assert.Null(bar.RenderTransform);
        Assert.Equal(76, batteryMeter.Width, 3);
        Assert.Equal(76, storageMeter.Width, 3);

        // Measure the exact width right after connection info hides.
        bar.Measure(new Size(440, 100));
        bar.Arrange(new Rect(0, 0, 440, 40));
        Assert.Contains("hide-disconnect-label", bar.Classes);
        Assert.Contains("hide-connection-label", bar.Classes);
        Assert.Null(bar.RenderTransform);
        Assert.Equal(76, batteryMeter.Width, 3);
        var fullAfterHideWidth = bar.DesiredSize.Width;

        // Narrowing further keeps spacings fixed and smoothly shrinks the meters.
        bar.Measure(new Size(fullAfterHideWidth - 16, 100));
        bar.Arrange(new Rect(0, 0, fullAfterHideWidth - 16, 40));
        Assert.Null(bar.RenderTransform);
        Assert.Equal(16, pill.Margin.Left, 3);
        Assert.Equal(10, pill.Padding.Left, 3);
        Assert.Equal(6, brand.Spacing, 3);
        Assert.Equal(5, batteryRow.ColumnSpacing, 3);
        Assert.Equal(8, disconnect.Margin.Left, 3);
        Assert.Equal(60, batteryMeter.Width, 3);
        Assert.Equal(batteryMeter.Width, storageMeter.Width, 3);

        bar.Measure(new Size(fullAfterHideWidth - 36, 100));
        bar.Arrange(new Rect(0, 0, fullAfterHideWidth - 36, 40));
        Assert.Null(bar.RenderTransform);
        Assert.Equal(40, batteryMeter.Width, 3);

        // Ultra-narrow: meters stay at 32, logo remains intact, and the whole bar scales smoothly horizontally.
        var minUnscaledWidth = fullAfterHideWidth - (76 - 32);
        var tightWidth = minUnscaledWidth - 30;
        bar.Measure(new Size(tightWidth, 100));
        bar.Arrange(new Rect(0, 0, tightWidth, 40));
        Assert.Equal(32, batteryMeter.Width, 3);
        Assert.Equal(16, pill.Margin.Left, 3);
        Assert.Equal(tightWidth, bar.DesiredSize.Width, 3);
        var scale = Assert.IsType<ScaleTransform>(bar.RenderTransform);
        Assert.Equal(tightWidth / minUnscaledWidth, scale.ScaleX, 4);

        // Expanding back restores unscaled layout, max meters, and all labels.
        bar.Measure(new Size(700, 100));
        bar.Arrange(new Rect(0, 0, 700, 40));
        Assert.Empty(bar.Classes);
        Assert.Null(bar.RenderTransform);
        Assert.Equal(76, batteryMeter.Width, 3);
    }

    private static Grid CreateResourceRow(ProgressBar meter)
    {
        var row = new Grid
        {
            Classes = { "header-resource-row" },
            ColumnDefinitions = new ColumnDefinitions("12,Auto,Auto"),
            ColumnSpacing = 5
        };
        var icon = new FixedBox(12, 12);
        var percent = new FixedBox(32, 14);
        Grid.SetColumn(icon, 0);
        Grid.SetColumn(meter, 1);
        Grid.SetColumn(percent, 2);
        row.Children.Add(icon);
        row.Children.Add(meter);
        row.Children.Add(percent);
        return row;
    }
}
