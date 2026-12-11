using System;
using System.Linq;
using System.Globalization;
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
    public static readonly StyledProperty<string> PositionTextProperty = AvaloniaProperty.Register<LuaCodeEditor, string>(nameof(PositionText), "");
    private readonly TextBox _editor;
    private readonly TextBlock _lines;
    private readonly TranslateTransform _gutterOffset = new();
    private ScrollViewer? _scroll;
    private int _lineCount;
    private bool _syncing;
    private readonly Grid _searchBar;
    private readonly TextBox _search;
    private readonly TextBlock _searchStatus;

    public LuaCodeEditor()
    {
        _editor = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.NoWrap,
            FontFamily = AppFonts.Mono, FontSize = 13, LineHeight = 20, Padding = new Thickness(10, 8),
            MaxLength = 256 * 1024, VerticalAlignment = VerticalAlignment.Stretch,
            ClearSelectionOnLostFocus = false, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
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
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ClipToBounds = true };
        grid.Children.Add(new Border { Child = _lines, ClipToBounds = true, MinWidth = 38 });
        Grid.SetColumn(_editor, 1);
        grid.Children.Add(_editor);
        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        _searchBar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 4, Margin = new Thickness(8), IsVisible = false };
        _search = new TextBox { PlaceholderText = Strings.Tools_EditorFind, MaxLength = 256, MinWidth = 60 };
        AutomationProperties.SetName(_search, Strings.Tools_EditorFind);
        _searchBar.Children.Add(_search);
        var previous = new Button { Content = "↑" };
        var next = new Button { Content = "↓" };
        var close = new Button { Content = "×" };
        AddSearchButton(previous, 1, Strings.Tools_EditorPrevious, () => Find(false));
        AddSearchButton(next, 2, Strings.Tools_EditorNext, () => Find(true));
        AddSearchButton(close, 3, Strings.Common_Close, CloseSearch);
        _searchStatus = new TextBlock { FontSize = 11, Margin = new Thickness(8, 0, 8, 4), IsVisible = false };
        var searchPanel = new StackPanel();
        searchPanel.Children.Add(_searchBar);
        searchPanel.Children.Add(_searchStatus);
        root.Children.Add(searchPanel);
        Grid.SetRow(grid, 1);
        root.Children.Add(grid);
        Content = root;
        _search.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Enter) { Find(!e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; }
            else if (e.Key == Key.Escape) { CloseSearch(); e.Handled = true; }
        }, RoutingStrategies.Tunnel);
        _search.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty) _searchStatus.IsVisible = false; };
        _editor.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty) UpdatePosition();
            if (e.Property != TextBox.TextProperty) return;
            UpdateLines();
            UpdatePosition();
            if (!_syncing) SetCurrentValue(TextProperty, _editor.Text ?? "");
        };
        _editor.AddHandler(KeyDownEvent, OnEditorKey, RoutingStrategies.Tunnel);
        _editor.TemplateApplied += (_, _) => AttachScroll();
        UpdateLines();
        UpdatePosition();
    }

    public string Text { get => GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string PositionText => GetValue(PositionTextProperty);
    public void FocusSource() => _editor.Focus();

    private void AddSearchButton(Button button, int column, string label, Action action)
    {
        button.Classes.Add("icon");
        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) => action();
        Grid.SetColumn(button, column);
        _searchBar.Children.Add(button);
    }

    public void OpenSearch()
    {
        _searchBar.IsVisible = true;
        var selected = _editor.SelectedText;
        if (selected.Length is > 0 and <= 256 && !selected.Contains('\n')) _search.Text = selected;
        _search.Focus();
        _search.SelectAll();
    }

    private void CloseSearch()
    {
        _searchBar.IsVisible = false;
        _searchStatus.IsVisible = false;
        FocusSource();
    }

    private void Find(bool forward)
    {
        var query = _search.Text ?? "";
        var text = _editor.Text ?? "";
        if (query.Length == 0 || text.Length == 0) return;
        var start = forward ? Math.Max(_editor.SelectionStart, _editor.SelectionEnd) : Math.Min(_editor.SelectionStart, _editor.SelectionEnd) - 1;
        var index = forward ? text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase)
            : start < 0 ? -1 : text.LastIndexOf(query, Math.Min(start, text.Length - 1), StringComparison.OrdinalIgnoreCase);
        if (index < 0) index = forward ? text.IndexOf(query, StringComparison.OrdinalIgnoreCase) : text.LastIndexOf(query, StringComparison.OrdinalIgnoreCase);
        _searchStatus.Text = index < 0 ? Strings.Tools_EditorNoMatch : "";
        _searchStatus.IsVisible = index < 0;
        if (index < 0) return;
        _editor.CaretIndex = index + query.Length;
        _editor.SelectionStart = index;
        _editor.SelectionEnd = index + query.Length;
    }

    private void UpdatePosition()
    {
        var text = _editor.Text ?? "";
        var caret = Math.Clamp(_editor.CaretIndex, 0, text.Length);
        var line = 1 + text.AsSpan(0, caret).Count('\n');
        var lineStart = caret == 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
        SetCurrentValue(PositionTextProperty, string.Format(CultureInfo.CurrentCulture, Strings.Tools_EditorPosition, line, caret - lineStart + 1));
    }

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
            if (_scroll is not null) _scroll.Offset = new Vector(0, 0);
            _searchStatus.IsVisible = false;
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
        var commandKey = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (e.Key == Key.F && e.KeyModifiers.HasFlag(commandKey)) { OpenSearch(); e.Handled = true; return; }
        if (e.Key == Key.Escape && _searchBar.IsVisible) { CloseSearch(); e.Handled = true; return; }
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
