using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using ReactiveUI;
using ReactiveUI.Primitives;
using Xunit;

namespace ChameLab.Tests;

[Collection(AppSettingsCollection.Name)]
public sealed class NavigationHistoryTests
{
    [Fact]
    public async Task BackVisitsPagesInReverseOrderWithoutRecordingTheReturn()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Cards);
        await NavigateAsync(main, main.Tools);
        await NavigateAsync(main, main.Settings);

        Assert.True(main.TryGoBack());
        Assert.Same(main.Tools, main.CurrentPage);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Cards, main.CurrentPage);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Connect, main.CurrentPage);
        Assert.False(main.TryGoBack());
    }

    [Fact]
    public async Task VisitingStartPageStillAllowsReturningToThePreviousPage()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Cards);
        await NavigateAsync(main, main.Connect);
        await NavigateAsync(main, main.Connect);

        Assert.True(main.TryGoBack());
        Assert.Same(main.Cards, main.CurrentPage);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Connect, main.CurrentPage);
        Assert.False(main.TryGoBack());
    }

    [Fact]
    public async Task BackClosesOverlaidNavigationBeforeConsumingHistory()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Cards);
        main.IsCompact = true;
        main.IsPaneOpen = true;

        Assert.True(main.TryGoBack());
        Assert.False(main.IsPaneOpen);
        Assert.Same(main.Cards, main.CurrentPage);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Connect, main.CurrentPage);
    }

    [Fact]
    public async Task ClosingScannedCardReturnsToChameleonAfterUnsavedWorkIsResolved()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Chameleon);
        await main.NavigateToContentAsync(main.Cards);
        main.Cards.OpenUnsavedCard(NewCard());

        Assert.Equal(main.Chameleon.Title, main.Cards.BackPageTitle);
        main.Cards.CloseCommand.Execute(null);
        Assert.True(main.Cards.IsConfirmingLeave);
        Assert.Same(main.Cards, main.CurrentPage);

        main.Cards.StayCommand.Execute(null);
        Assert.False(main.Cards.IsConfirmingLeave);
        Assert.Same(main.Cards, main.CurrentPage);
        Assert.NotNull(main.Cards.Form);

        main.Cards.CloseCommand.Execute(null);
        main.Cards.DiscardAndLeaveCommand.Execute(null);
        Assert.Same(main.Chameleon, main.CurrentPage);
        Assert.Null(main.Cards.Form);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Connect, main.CurrentPage);
        Assert.False(main.TryGoBack());
    }

    [Fact]
    public async Task NestedShortcutsRestoreTheCallersReturnDestination()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Chameleon);
        await main.NavigateToContentAsync(main.Slots);
        await main.NavigateToContentAsync(main.Cards);
        main.Cards.OpenUnsavedCard(NewCard());

        main.Cards.CloseCommand.Execute(null);
        main.Cards.DiscardAndLeaveCommand.Execute(null);
        Assert.Same(main.Slots, main.CurrentPage);

        main.Slots.CloseCommand.Execute(null);
        Assert.Same(main.Chameleon, main.CurrentPage);
    }

    [Fact]
    public async Task ClosingCardOpenedInsideLibraryKeepsTheLibraryPage()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Cards);
        main.Cards.OpenUnsavedCard(NewCard());

        main.Cards.CloseCommand.Execute(null);
        main.Cards.DiscardAndLeaveCommand.Execute(null);
        Assert.Same(main.Cards, main.CurrentPage);
        Assert.True(main.Cards.IsPickingSource);
        Assert.Null(main.Cards.BackPageTitle);
    }

    [Fact]
    public async Task ToolsMenuResumesOpenToolThenReturnsToToolsRoot()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Tools);
        main.Tools.OpenHfCommand.Execute(null);
        await NavigateAsync(main, main.Cards);

        main.OpenTabCommand.Execute(main.Tools);
        Assert.Same(main.Tools, main.CurrentPage);
        Assert.True(main.Tools.IsHf);

        main.OpenTabCommand.Execute(main.Tools);
        Assert.Same(main.Tools, main.CurrentPage);
        Assert.True(main.Tools.IsHome);

        main.OpenTabCommand.Execute(main.Tools);
        Assert.True(main.Tools.IsHome);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Cards, main.CurrentPage);
    }

    [Fact]
    public async Task ToolsMenuReturnsToRootEvenWhenToolWasOpenedByShortcut()
    {
        var main = CreateMain();
        await NavigateAsync(main, main.Cards);
        await main.NavigateToContentAsync(main.Tools);
        main.Tools.OpenCompareCommand.Execute(null);

        main.OpenTabCommand.Execute(main.Tools);
        Assert.Same(main.Tools, main.CurrentPage);
        Assert.True(main.Tools.IsHome);
        Assert.True(main.TryGoBack());
        Assert.Same(main.Cards, main.CurrentPage);
    }

    private static CardSave NewCard() => new()
    {
        Name = "Scanned card",
        Tag = TagSpecificType.Em410x,
        Uid = [1, 2, 3, 4, 5],
    };

    private static Task NavigateAsync(MainViewModel main, PageViewModelBase page) =>
        System.Reactive.Threading.Tasks.TaskObservableExtensions.ToTask(
            ((ReactiveCommand<PageViewModelBase, RxVoid>)main.NavigateCommand).Execute(page));

    private static MainViewModel CreateMain()
    {
        var store = new MemoryKeyValueStore();
        var device = new DeviceService([]);
        return new MainViewModel(device, new CardLibrary(store), new DictionaryLibrary(store),
            new FirmwareUpdateService(device, [], new WakeLockService()));
    }
}
