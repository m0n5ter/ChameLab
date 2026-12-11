using System;
using Avalonia.Controls;
using Avalonia.Threading;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

public partial class PluginEditorView : UserControl
{
    private PluginEditorViewModel? _editorViewModel;
    public PluginEditorView()
    {
        InitializeComponent();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && IsEffectivelyVisible)
                Dispatcher.UIThread.Post(() => SourceEditor.FocusSource(), DispatcherPriority.Loaded);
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
            Dispatcher.UIThread.Post(() => SourceEditor.FocusSource(), DispatcherPriority.Loaded);
    }
}
