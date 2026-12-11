using System;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using ChameLab.Localization;

namespace ChameLab.Controls;

/// <summary>Monospaced source editing with a scrolling line gutter, indentation, and native undo/redo.</summary>
public sealed class LuaCodeEditor : UserControl
{
    public static readonly StyledProperty<string> TextProperty = AvaloniaProperty.Register<LuaCodeEditor, string>(
        nameof(Text), "", defaultBindingMode: BindingMode.TwoWay);
    private readonly TextBox _editor;
    private readonly TextBlock _lines;
    private readonly TranslateTransform _gutterOffset = new();
    private ScrollViewer? _scroll;
    private int _lineCount;
    private bool _syncing;

    public LuaCodeEditor()
    {
        _editor = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = AppFonts.Mono, FontSize = 13, LineHeight = 20, Padding = new Thickness(10, 8),
            MaxLength = 256 * 1024, VerticalAlignment = VerticalAlignment.Stretch,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_editor, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(_editor, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_editor, Strings.Tools_LuaEditor);
        _lines = new TextBlock
        {
            FontFamily = AppFonts.Mono, FontSize = 13, LineHeight = 20, TextAlignment = TextAlignment.Right,
            Margin = new Thickness(8, 9), Opacity = 0.5, RenderTransform = _gutterOffset,
            IsHitTestVisible = false,
        };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(new Border { Child = _lines, ClipToBounds = true, MinWidth = 40 });
        Grid.SetColumn(_editor, 1);
        grid.Children.Add(_editor);
        Content = grid;
        _editor.PropertyChanged += (_, e) =>
        {
            if (e.Property != TextBox.TextProperty) return;
            UpdateLines();
            if (!_syncing) SetCurrentValue(TextProperty, _editor.Text ?? "");
        };
        _editor.AddHandler(KeyDownEvent, OnEditorKey, RoutingStrategies.Tunnel);
        _editor.TemplateApplied += (_, _) => AttachScroll();
        UpdateLines();
    }

    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public void FocusSource() => _editor.Focus();

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _editor.ApplyTemplate();
        AttachScroll();
    }

    private void AttachScroll()
    {
        if (_scroll is not null) _scroll.ScrollChanged -= OnScrollChanged;
        _scroll = _editor.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
        if (_scroll is not null) _scroll.ScrollChanged += OnScrollChanged;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_scroll is not null) _scroll.ScrollChanged -= OnScrollChanged;
        _scroll = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e) => _gutterOffset.Y = -(_scroll?.Offset.Y ?? 0);

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != TextProperty || _editor is null || _editor.Text == Text) return;
        _syncing = true;
        try
        {
            _editor.IsUndoEnabled = false;
            _editor.Text = Text;
            _editor.IsUndoEnabled = true;
            _editor.CaretIndex = 0;
        }
        finally { _syncing = false; }
    }

    private void UpdateLines()
    {
        var count = 1 + (_editor.Text ?? "").Count(c => c == '\n');
        if (count == _lineCount) return;
        _lineCount = count;
        _lines.Text = string.Join('\n', Enumerable.Range(1, count));
    }

    private void OnEditorKey(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        var text = _editor.Text ?? "";
        var start = Math.Min(_editor.SelectionStart, _editor.SelectionEnd);
        var end = Math.Max(_editor.SelectionStart, _editor.SelectionEnd);
        var lineStart = start == 0 ? 0 : text.LastIndexOf('\n', start - 1) + 1;
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            var indent = new string(text.AsSpan(lineStart, start - lineStart).ToString().TakeWhile(c => c is ' ' or '\t').ToArray());
            _editor.SelectedText = "\n" + indent;
            e.Handled = true;
        }
        else if (e.Key == Key.Tab)
        {
            var unindent = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (!unindent && !text.AsSpan(start, end - start).Contains('\n')) _editor.SelectedText = "    ";
            else
            {
                var selected = text[lineStart..end].Split('\n');
                var replacement = string.Join('\n', selected.Select(line => unindent
                    ? line.StartsWith('\t') ? line[1..] : line[Math.Min(4, line.TakeWhile(c => c == ' ').Count())..]
                    : "    " + line));
                _editor.SelectionStart = lineStart;
                _editor.SelectionEnd = end;
                _editor.SelectedText = replacement;
                _editor.SelectionStart = lineStart;
                _editor.SelectionEnd = lineStart + replacement.Length;
            }
            e.Handled = true;
        }
    }
}
