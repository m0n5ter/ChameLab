using Avalonia;
using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Media;
using ChameLab.Controls;
using Xunit;

namespace ChameLab.Tests;

public class ActionRowTests
{
    private sealed class ActionButton : Control
    {
        protected override Size MeasureOverride(Size availableSize) =>
            new(Classes.Contains(ActionRow.IconicClass) ? 40 : 100, 40);
    }

    private sealed class FixedLabel : TextBlock
    {
        protected override Size MeasureOverride(Size availableSize) => new(100, 20);
    }

    private sealed class LabeledButton : Button
    {
        public TextBlock Label { get; } = new FixedLabel();

        public LabeledButton()
        {
            Content = new StackPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 6,
                Children = { new Border { Width = 16, Height = 16 }, Label },
            };
            Template = new FuncControlTemplate<Button>((button, _) => new CenteringHost((Control)button.Content!));
            ApplyTemplate();
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            Label.IsVisible = !Classes.Contains(ActionRow.IconicClass);
            var content = (Control)Content!;
            content.Measure(Size.Infinity);
            return new Size(content.DesiredSize.Width + 24, 40);
        }
    }

    [Fact]
    public void PrimaryLabelUsesRemainingWidthAfterLowerPrioritiesCollapseAndRecoversWhenWidened()
    {
        var buttons = Enumerable.Range(0, 4).Select(_ => new LabeledButton()).ToArray();
        var row = new ActionRow { Spacing = 8, KeepPrimaryLabel = true };
        for (var i = 0; i < buttons.Length; i++)
        {
            ActionRow.SetPriority(buttons[i], i);
            row.Children.Add(buttons[i]);
        }

        row.Measure(new Size(430, 100));
        Assert.All(buttons.Take(2), b => Assert.Contains(ActionRow.IconicClass, b.Classes));
        Assert.All(buttons.Skip(2), b => Assert.DoesNotContain(ActionRow.IconicClass, b.Classes));

        row.Measure(new Size(250, 100));
        Assert.All(buttons.Take(3), b => Assert.Contains(ActionRow.IconicClass, b.Classes));
        Assert.DoesNotContain(ActionRow.IconicClass, buttons[3].Classes);
        Assert.Equal(60, buttons[3].Label.MaxWidth);
        Assert.Equal(TextTrimming.CharacterEllipsis, buttons[3].Label.TextTrimming);
        Assert.Equal(250, row.DesiredSize.Width);

        row.Measure(new Size(700, 100));
        Assert.All(buttons, b => Assert.DoesNotContain(ActionRow.IconicClass, b.Classes));
        Assert.True(double.IsPositiveInfinity(buttons[3].Label.MaxWidth));
        Assert.Equal(TextTrimming.None, buttons[3].Label.TextTrimming);
    }

    [Fact]
    public void LabelsStayVisibleWhenTwoButtonsFitAndCollapseByPriorityWhenNeeded()
    {
        var primary = new ActionButton();
        var secondary = new ActionButton();
        ActionRow.SetPriority(primary, 2);
        var row = new ActionRow { Spacing = 6, Wrap = true, Children = { primary, secondary } };
        row.Measure(new Size(210, 500));
        Assert.DoesNotContain(ActionRow.IconicClass, primary.Classes);
        Assert.DoesNotContain(ActionRow.IconicClass, secondary.Classes);

        row.Measure(new Size(150, 500));
        Assert.DoesNotContain(ActionRow.IconicClass, primary.Classes);
        Assert.Contains(ActionRow.IconicClass, secondary.Classes);

        row.Measure(new Size(210, 500));
        Assert.DoesNotContain(ActionRow.IconicClass, secondary.Classes);
    }

    [Fact]
    public void IconButtonsWrapOnlyWhenTheyCannotFitAndStayInsideThePanel()
    {
        var row = new ActionRow { Wrap = true, Spacing = 6 };
        for (var i = 0; i < 4; i++) row.Children.Add(new ActionButton());
        row.Measure(new Size(100, 500));
        Assert.Equal(86, row.DesiredSize.Height);
        row.Arrange(new Rect(0, 0, 100, row.DesiredSize.Height));
        foreach (var child in row.Children)
        {
            Assert.Contains(ActionRow.IconicClass, child.Classes);
            Assert.InRange(child.Bounds.Right, 0, 100);
            Assert.InRange(child.Bounds.Bottom, 0, 86);
        }
        Assert.Equal(46, row.Children[2].Bounds.Y);
    }

    [Theory]
    [InlineData(0, 32, 36, 0, 1)]
    [InlineData(16, 32, 36, 0.5, 1)]
    [InlineData(38, 32, 36, 1, 5 / 6.0)]
    [InlineData(1000, 32, 36, 1, ActionRow.MinIconScale)]
    [InlineData(10, 0, 36, 0, 26 / 36.0)]
    public void PlanTakesGapsAndPaddingFirstThenNarrowsTheIcons(
        double excess, double reducible, double content, double factor, double scale)
    {
        var plan = ActionRow.Plan(excess, reducible, content);
        Assert.Equal(factor, plan.Factor, 6);
        Assert.Equal(scale, plan.Scale, 6);
    }

    [Fact]
    public void IconsTooWideForTheRowCloseTheirGapsDownToTheMinimum()
    {
        var row = new ActionRow { Spacing = 8 };
        for (var i = 0; i < 4; i++) row.Children.Add(new ActionButton());
        row.Measure(new Size(178, 100));
        row.Arrange(new Rect(0, 0, 178, 40));
        // 4 × 40 + 3 × 8 = 184, 6 too wide: each gap loses 2.
        Assert.Equal(new[] { 0.0, 46, 92, 138 }, row.Children.Select(c => c.Bounds.X));

        row.Measure(new Size(100, 100));
        row.Arrange(new Rect(0, 0, 100, 40));
        Assert.Equal(120 + 3 * ActionRow.MinGap, row.Children[3].Bounds.X);
    }

    [Fact]
    public void ARowMeasuredAgainInTheSamePlaceIsArrangedAgain()
    {
        // As on Android while another activity covers the app: measured at no width, arranged in its
        // full place; then measured again at the full width and arranged in the same place.
        var row = new ActionRow { Spacing = 8 };
        for (var i = 0; i < 4; i++) row.Children.Add(new ActionButton());
        var place = new Rect(0, 0, 400, 40);
        row.Measure(new Size(0, 100));
        row.Arrange(place);
        Assert.Equal(40 + ActionRow.MinGap, row.Children[1].Bounds.X);

        row.Measure(new Size(400, 100));
        row.Arrange(place);
        // 4 × 100 + 3 × 8 = 424: the last button drops its label.
        Assert.Equal(new[] { 0.0, 108, 216, 324 }, row.Children.Select(c => c.Bounds.X));
    }

    /// <summary>
    /// Stands in for a button template's content presenter: a ContentPresenter only builds its
    /// child under a logical root, which these tests have none of.
    /// </summary>
    private sealed class CenteringHost : Control
    {
        private readonly Control _child;

        public CenteringHost(Control child)
        {
            _child = child;
            VisualChildren.Add(child);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            _child.Measure(availableSize);
            return _child.DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var width = Math.Min(finalSize.Width, _child.DesiredSize.Width);
            _child.Arrange(new Rect((finalSize.Width - width) / 2, 0, width, finalSize.Height));
            return finalSize;
        }
    }

    private static Button IconButton() => new()
    {
        Width = 40,
        Content = new Border { Width = 18, Height = 18 },
        Template = new FuncControlTemplate<Button>((button, _) => new CenteringHost((Control)button.Content!)),
    };

    [Fact]
    public void ButtonsShrinkTheirSidesWithTheGapsThenNarrowTheirIconsAndRecoverWithRoom()
    {
        var first = IconButton();
        var second = IconButton();
        var row = new ActionRow { Spacing = 8, Children = { first, second } };

        // 40 + 8 + 40 = 88; reducible: the gap's 4 and 7 on each side of either icon, 32 in all.
        row.Measure(new Size(72, 100));
        row.Arrange(new Rect(0, 0, 72, 40));
        Assert.Equal(33, first.Bounds.Width, 6);
        Assert.Equal(39, second.Bounds.X, 6);
        Assert.Null(first.Content is Control c ? c.RenderTransform : null);

        // 38 too wide: 32 from the sides and the gap, the last 6 from the icons' 36.
        row.Measure(new Size(50, 100));
        row.Arrange(new Rect(0, 0, 50, 40));
        Assert.Equal(23, first.Bounds.Width, 6);
        Assert.Equal(27, second.Bounds.X, 6);
        var icon = (Control)first.Content!;
        Assert.Equal(5 / 6.0, ((ScaleTransform)icon.RenderTransform!).ScaleX, 6);
        Assert.Equal(15, icon.Bounds.Width + icon.Margin.Right, 6);

        row.Measure(new Size(200, 100));
        row.Arrange(new Rect(0, 0, 200, 40));
        Assert.Equal(40, first.Width);
        Assert.Equal(48, second.Bounds.X, 6);
        Assert.Null(icon.RenderTransform);
        Assert.Equal(default, icon.Margin);
    }

    [Fact]
    public void PushRightSplitsLeadingButtonLeftAndOthersRightAndCollapsesAllWhenNarrow()
    {
        var add = new ActionButton();
        var edit = new ActionButton();
        var del = new ActionButton();
        ActionRow.SetPriority(add, 6);
        ActionRow.SetPriority(edit, 4);
        ActionRow.SetPriority(del, 0);
        ActionRow.SetPushRight(edit, true);
        ActionRow.SetPushRight(del, true);

        var row = new ActionRow { Spacing = 8, RightAlignButtons = true, Children = { add, edit, del } };

        // Plenty of width: add stays at X = 0, edit and del align to the right edge of 400.
        row.Measure(new Size(400, 100));
        row.Arrange(new Rect(0, 0, 400, 40));
        Assert.Equal(0, add.Bounds.X, 6);
        Assert.Equal(400 - 100, del.Bounds.X, 6);
        Assert.Equal(400 - 100 - 8 - 100, edit.Bounds.X, 6);
        Assert.All(row.Children, c => Assert.DoesNotContain(ActionRow.IconicClass, c.Classes));

        // Narrow width: add collapses to iconic alongside the rest and never exceeds 150.
        row.Measure(new Size(150, 100));
        row.Arrange(new Rect(0, 0, 150, 40));
        Assert.All(row.Children, c => Assert.Contains(ActionRow.IconicClass, c.Classes));
        Assert.Equal(150 - 40, del.Bounds.X, 6);
        Assert.True(del.Bounds.Right <= 150.001);
    }
}
