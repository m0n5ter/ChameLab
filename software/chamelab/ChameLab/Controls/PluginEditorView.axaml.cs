using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

public partial class PluginEditorView : UserControl
{
    private PluginEditorViewModel? _editorViewModel;
    public PluginEditorView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => KeyboardHint.IsVisible = e.NewSize.Width >= 700;
        AddHandler(KeyDownEvent, OnEditorKey, RoutingStrategies.Tunnel);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsEffectivelyVisible)
                Dispatcher.UIThread.Post(FocusEditor, DispatcherPriority.Loaded);
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (_editorViewModel is not null) _editorViewModel.PropertyChanged -= OnEditorChanged;
        base.OnDataContextChanged(e);
        _editorViewModel = DataContext as PluginEditorViewModel;
        if (_editorViewModel is not null) _editorViewModel.PropertyChanged += OnEditorChanged;
    }

    private void OnEditorChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PluginEditorViewModel.IsOpen) && DataContext is PluginEditorViewModel { IsOpen: true })
            Dispatcher.UIThread.Post(FocusEditor, DispatcherPriority.Loaded);
        else if (e.PropertyName == nameof(PluginEditorViewModel.IsConfirmingDiscard) && DataContext is PluginEditorViewModel { IsOpen: true, IsConfirmingDiscard: false })
            Dispatcher.UIThread.Post(() => SourceEditor.FocusSource(), DispatcherPriority.Loaded);
    }

    private void FocusEditor()
    {
        if (DataContext is not PluginEditorViewModel { IsOpen: true } model) return;
        if (model.IsNew) { ToolNameBox.Focus(); ToolNameBox.SelectAll(); }
        else SourceEditor.FocusSource();
    }

    private void OnFind(object? sender, RoutedEventArgs e) => SourceEditor.OpenSearch();

    private void OnEditorKey(object? sender, KeyEventArgs e)
    {
        var modifier = OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;
        if (!e.KeyModifiers.HasFlag(modifier) || DataContext is not PluginEditorViewModel model) return;
        var command = e.Key switch { Key.S => model.SaveCommand, Key.Enter => model.ValidateCommand, _ => null };
        if (command is null) return;
        if (command.CanExecute(null)) command.Execute(null);
        e.Handled = true;
    }
}
