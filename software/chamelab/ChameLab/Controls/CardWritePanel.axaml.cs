using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using ChameLab.ViewModels;

namespace ChameLab.Controls;

public partial class CardWritePanel : UserControl
{
    public CardWritePanel() => InitializeComponent();

    private async void OnCopyWriteT55xxKey(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not CardsViewModel vm || vm.WriteT55xxFoundKeyText() is not { } text
            || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;
        try { await clipboard.SetTextAsync(text); }
        catch { return; }
        vm.NotifyKeysCopied(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }
}
