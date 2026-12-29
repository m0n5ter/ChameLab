using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Reactive.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.Transport;
using ChameLab.ViewModels;
using ReactiveUI;
using RxVoid = ReactiveUI.Primitives.RxVoid;
using Xunit;

namespace ChameLab.Tests;

public class StoredProfilesTests
{
    private static LfCycleCard Lf(int index) => new(TagSpecificType.Em410x,
        [1, 2, (byte)(index >> 8), (byte)index, 5], 120000 + index);
    private static StoredHfCard Hf(int index) => new(0, HfCompactCodec.FromCardSave(new CardSave
        { Tag = index % 2 == 0 ? TagSpecificType.Mifare1024 : TagSpecificType.Ntag216, Uid = [4, 5, (byte)(index >> 8), (byte)index], Atqa = [4, 0], Sak = 8 }));

    [Fact]
    public async Task HfSlotReadsOnlySelectedCardAndReordersUnloadedRecordsByKey()
    {
        var transport = new ProfileTransport { SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var cards = Enumerable.Range(0, 20).Select(index => new StoredHfCard(0,
            HfCompactCodec.FromCardSave(new CardSave
            {
                Tag = TagSpecificType.Mifare4096, Uid = [4, 5, 6, (byte)index], Atqa = [2, 0], Sak = 0x18,
            }), new ProfileMetadata(Guid.NewGuid(), $"Card {index}"))).ToArray();
        await client.SetHfProfilesAsync(1, new HfCardList(cards));
        var uploads = transport.Uploads;
        transport.Requests.Clear();
        var bank = new StoredProfilesViewModel(device, 1, true, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.Equal(20, bank.Cards.Count);
        Assert.DoesNotContain(Command.HfReadProfile, transport.Requests);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var side = new SlotSideViewModel(TagSenseType.Hf, new SlotInfo { Index = 1 }, library,
            false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, _ => { }, () => { });
        var selected = Assert.IsType<ProfileSlotCardViewModel>(list.SelectedCard);
        await selected.WaitForMatchAsync();
        Assert.Equal("Card 19", list.Cards[19].Title);
        Assert.Single(list.Cards, row => row.HasReadCard);
        var reads = transport.Requests.Count(command => command == Command.HfReadProfile);
        Assert.InRange(reads, 1, 5);
        list.SelectedCard = list.Cards[19];
        await Assert.IsType<ProfileSlotCardViewModel>(list.SelectedCard).WaitForMatchAsync();
        Assert.Equal(2 * reads, transport.Requests.Count(command => command == Command.HfReadProfile));
        list.SelectedCard = selected;
        bank.MoveItem(5, 6);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(uploads, transport.Uploads);
        Assert.Equal(2 * reads, transport.Requests.Count(command => command == Command.HfReadProfile));
        var saved = await client.GetHfProfileIndexAsync(1);
        Assert.Equal(cards[5].Card.Uid, saved!.Cards[6].Uid);
        Assert.Equal(cards[5].Meta, saved.Cards[6].Meta);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PickerExcludesExistingAndPendingProfilesByGuid(bool hf)
    {
        var transport = new ProfileTransport { SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var first = hf ? StoredCardLists.ToCardSave(Hf(0).Card)
            : new CardSave { Tag = Lf(0).Type, Uid = Lf(0).Id };
        first.Name = "First";
        var second = first.Clone();
        second.Name = "Second";
        await library.AddAsync(first);
        await library.AddAsync(second);
        var meta = ProfileMetadata.FromCard(first);
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([new(0, HfCompactCodec.FromCardSave(first), meta)]));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0)], Metadata: [meta]));

        var editor = new SlotEditorViewModel(device, library, new SlotInfo { Index = 1 }, () => { }, _ => { })
            { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            var profiles = hf ? editor.HfProfiles : editor.LfProfiles;
            await profiles.LoadAsync();
            profiles.AddCommand.Execute(null);
            Assert.Equal(second.Id, Assert.Single(editor.PickerCards).Id);

            first.Id = Guid.Parse(first.Id).ToString("B").ToUpperInvariant();
            profiles.Add(first);
            Assert.Single(profiles.Cards);

            profiles.Add(second);
            Assert.Equal(2, profiles.Cards.Count);
            Assert.Empty(editor.PickerCards);
            profiles.Add(second);
            Assert.Equal(2, profiles.Cards.Count);

            profiles.Remove(profiles.Cards[1]);
            Assert.Equal(second.Id, Assert.Single(editor.PickerCards).Id);
        }
        finally { editor.Abandon(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddingAndRemovingCardsKeepsRowsAndEditorAcrossSavesAndLiveRefresh(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        // Identical cards still represent separate stored entries and must retain their own rows.
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([Hf(0), Hf(0)]));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0), Lf(0)]));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        StoredProfilesViewModel Bank() => new(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        var bank = Bank();
        await bank.LoadAsync();
        var library = new CardLibrary(new MemoryKeyValueStore());
        var side = new SlotSideViewModel(hf ? TagSenseType.Hf : TagSenseType.Lf, new SlotInfo { Index = 1 }, library,
            false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, _ => { }, () => { });
        // Busy disables input through the section; it must not hide Add or the drag hint.
        var busy = typeof(PageViewModelBase).GetProperty(nameof(PageViewModelBase.IsBusy))!;
        busy.SetValue(bank, true);
        Assert.True(list.IsBusy);
        Assert.True(list.CanAdd);
        Assert.All(list.Cards, row => Assert.True(row.CanAdd));
        Assert.True(list.CanReorder);
        busy.SetValue(bank, false);
        var sources = bank.Cards.ToArray();
        var rows = list.Cards.ToArray();
        var changes = new List<NotifyCollectionChangedAction>();
        var displayedChanges = new List<NotifyCollectionChangedAction>();
        bank.Cards.CollectionChanged += (_, change) => changes.Add(change.Action);
        list.Cards.CollectionChanged += (_, change) => displayedChanges.Add(change.Action);
        var supportNotifications = 0;
        var dirtyNotifications = 0;
        bank.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(bank.Supported) or nameof(bank.HasStoredList)) supportNotifications++;
            if (change.PropertyName == nameof(bank.IsDirty)) dirtyNotifications++;
        };

        bank.Add(hf ? StoredCardLists.ToCardSave(Hf(0).Card) : new CardSave { Tag = TagSpecificType.Em410x, Uid = Lf(0).Id });
        var addedSource = bank.Cards[2];
        var addedRow = list.Cards[2];
        Assert.Same(addedRow, list.RevealCard);
        var editor = addedRow.ParserResults;
        Assert.True(await bank.SavePendingAsync());
        if (hf) Assert.NotEqual(0, addedSource.Hf!.Key);
        var uploads = transport.Uploads;
        for (var i = 0; i < 2; i++)
        {
            var snapshot = Bank();
            await snapshot.LoadAsync();
            bank.ApplySnapshot(snapshot);
            await bank.LoadAsync();
        }
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add }, changes);
        Assert.Equal(changes, displayedChanges);
        Assert.Same(sources[0], bank.Cards[0]);
        Assert.Same(sources[1], bank.Cards[1]);
        Assert.Same(addedSource, bank.Cards[2]);
        Assert.Same(rows[0], list.Cards[0]);
        Assert.Same(rows[1], list.Cards[1]);
        Assert.Same(addedRow, list.SelectedCard);
        Assert.Same(addedRow, list.RevealCard);
        Assert.Same(editor, list.SelectedCard!.ParserResults);
        Assert.Equal(2, dirtyNotifications);

        bank.Remove(sources[0]);
        Assert.True(await bank.SavePendingAsync());
        var finalSnapshot = Bank();
        await finalSnapshot.LoadAsync();
        bank.ApplySnapshot(finalSnapshot);
        Assert.Equal(new[] { NotifyCollectionChangedAction.Add, NotifyCollectionChangedAction.Remove }, changes);
        Assert.Equal(changes, displayedChanges);
        Assert.Same(sources[1], bank.Cards[0]);
        Assert.Same(addedSource, bank.Cards[1]);
        Assert.Same(rows[1], list.Cards[0]);
        Assert.Same(addedRow, list.SelectedCard);
        Assert.Same(editor, list.SelectedCard!.ParserResults);
        Assert.Equal(0, supportNotifications);
        Assert.Equal(4, dirtyNotifications);
        Assert.Equal(uploads, transport.Uploads);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfSelectProfile or Command.LfSelectProfile);
        bank.Remove(addedSource);
        Assert.Null(list.RevealCard);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedCardSectionKeepsActionsSelectionAndDragOrderForBothBands(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList(Enumerable.Range(0, 12).Select(Hf).ToArray()));
        else await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 12).Select(Lf).ToArray()));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        var library = new CardLibrary(new MemoryKeyValueStore());
        CardSave? opened = null;
        var side = new SlotSideViewModel(hf ? TagSenseType.Hf : TagSenseType.Lf, new SlotInfo { Index = 1 }, library,
            false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, card => opened = card, () => { });
        Assert.Equal(12, list.Cards.Count);
        Assert.True(list.CanAdd);
        Assert.True(list.CanReorder);
        list.SelectedCard = list.Cards[5];
        Assert.Equal(0, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        var edited = list.SelectedCard!;
        var first = list.Cards[0];
        edited.OpenCommand.Execute(null);
        Assert.NotNull(opened);
        Assert.Equal(hf, opened.Sense == TagSenseType.Hf);
        Assert.NotNull(edited.SaveCommand);
        Assert.NotNull(edited.RemoveCommand);
        list.MoveItem(0, 11);
        list.CommitOrder();
        Assert.Same(first, list.Cards[11]);
        Assert.Same(edited, list.SelectedCard);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(11, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(4, list.Cards.IndexOf(list.SelectedCard!));
        list.Cards[4].RemoveCommand.Execute(null);
        Assert.Equal(11, list.Cards.Count);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(11, hf ? (await client.GetHfProfilesAsync(1))!.Cards.Length : (await client.GetLfProfilesAsync(1))!.Cards.Length);
        list.OpenItem(list.Cards[2]);
        Assert.Same(list.Cards[2], list.SelectedCard);
        Assert.Equal(10, hf ? (await client.GetHfProfilesAsync(1))!.SelectedIndex : (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfSelectProfile or Command.LfSelectProfile);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownSingleProfileUsesSlotNickWhenOpenedAndSaved(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([Hf(0)]));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0)]));

        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, HfType = Hf(0).Card.Type, HfNick = "Office", LfType = Lf(0).Type, LfNick = "Garage" };
        var expectedName = hf ? info.HfNick : info.LfNick;
        CardSave? opened = null;
        var editor = new SlotEditorViewModel(device, library, info, () => { }, card => opened = card);
        await (hf ? editor.HfProfiles : editor.LfProfiles).LoadAsync();
        var section = hf ? editor.HfCardSection : editor.LfCardSection;
        var row = Assert.IsType<ProfileSlotCardViewModel>(Assert.Single(section.Cards));
        await row.WaitForMatchAsync();
        Assert.True(row.IsUnknownCard);
        Assert.Equal(expectedName, row.Title);
        row.OpenCommand.Execute(null);
        Assert.Equal(expectedName, opened?.Name);
        CardSave? saved = null;
        section.CardSaved += card => saved = card;
        row.SaveCommand.Execute(null);
        Assert.NotNull(saved);
        Assert.Equal(expectedName, (await library.GetCardAsync(saved.Id))?.Name);
        editor.Abandon();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CommonSectionsAutosaveNewCardsWithoutASeparatePanel(bool hf)
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), new SlotInfo { Index = 1 },
            () => applied.TrySetResult(), _ => { }) { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromMilliseconds(20) };
        await editor.HfProfiles.LoadAsync();
        await editor.LfProfiles.LoadAsync();
        var reboundSections = 0;
        editor.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(editor.HfCardSection) or nameof(editor.LfCardSection)) reboundSections++;
        };
        Assert.IsType<ProfileSlotListViewModel>(editor.HfCardSection);
        Assert.IsType<ProfileSlotListViewModel>(editor.LfCardSection);
        var profiles = hf ? editor.HfProfiles : editor.LfProfiles;
        profiles.Add(hf ? StoredCardLists.ToCardSave(Hf(0).Card)
            : new CardSave { Tag = Lf(0).Type, Uid = Lf(0).Id });
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Single((hf ? editor.HfCardSection : editor.LfCardSection).Cards);
        Assert.False(profiles.IsDirty);
        Assert.Equal(1, hf ? (await client.GetHfProfilesAsync(1))!.Cards.Length : (await client.GetLfProfilesAsync(1))!.Cards.Length);
        Assert.Equal(0, reboundSections);
    }

    [Fact]
    public async Task OpeningSlotWithLegacyLfCycleLoadsCardsBeforeSwitchingToProfiles()
    {
        var primary = Lf(0);
        var cycle = new LfCardCycle([Lf(1), new LfCycleCard(TagSpecificType.Viking, [1, 2, 3, 4], 134200)])
        {
            PrimaryFrequencyHz = primary.FrequencyHz,
            Mode = LfCycleMode.WhilePresent,
            Bursts = 3,
            GapSteps = 2,
        };
        var transport = new ProfileTransport { SupportsMode = true, LegacyLfPrimary = primary, LegacyLfCycle = cycle, RuntimeIndex = 2 };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var info = new SlotInfo { Index = 1, LfType = primary.Type, LfCycle = cycle, LfEnabled = false };
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), info, () => { }, _ => { })
            { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            await editor.OnActivatedAsync();

            var list = Assert.IsType<ProfileSlotListViewModel>(editor.LfCardSection);
            Assert.Equal(3, list.Cards.Count);
            Assert.All(new[] { primary }.Concat(cycle.Extras).Zip(editor.LfProfiles.Cards),
                pair => Assert.True(pair.First.SameAs(pair.Second.Lf!)));
            Assert.True(list.Cards[2].IsCurrentCycleCard);
            Assert.Equal(primary.Type, editor.Lf.SavedType);
            Assert.Equal(new CardSwitchSettings(CardSwitchMode.WhilePresent, 3, 2), editor.LfProfiles.CurrentSwitchSettings);
            Assert.False(editor.LfProfiles.HasStoredList);
            Assert.False(editor.IsSlotEnabled);
            Assert.False(editor.HasPendingChanges);
            Assert.DoesNotContain(Command.LfSetSlotProfiles, transport.Requests);
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public async Task LegacyLfListMigratesOnEditAndCanGrowPastEightAndOnePage()
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var editor = new SlotEditorViewModel(device, library, new SlotInfo { Index = 1 }, () => { }, _ => { })
            { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            var legacy = Enumerable.Range(0, 8).Select(Lf).ToArray();
            await editor.LfProfiles.LoadAsync(legacy, 5);
            var list = Assert.IsType<ProfileSlotListViewModel>(editor.LfCardSection);
            var rows = list.Cards.ToArray();
            Assert.Equal("8", list.CountLabel);
            Assert.True(list.CanAdd);
            Assert.False(editor.LfProfiles.HasStoredList);
            Assert.False(editor.HasPendingChanges);
            Assert.True(rows[5].IsCurrentCycleCard);
            Assert.DoesNotContain(Command.LfSetSlotProfiles, transport.Requests);

            list.AddCommand.Execute(null);
            Assert.True(editor.IsPicking);
            Assert.Equal(ChameLab.Localization.Strings.Slots_AddSavedLf, editor.PickerTitle);
            editor.PickSavedCard(editor.Lf, new CardSave { Tag = Lf(8).Type, Uid = Lf(8).Id });
            editor.ClosePickerCommand.Execute(null);
            Assert.Equal(9, list.Cards.Count);
            for (var i = 9; i < 40; i++)
                editor.PickSavedCard(editor.Lf, new CardSave { Tag = Lf(i).Type, Uid = Lf(i).Id });
            Assert.True(await editor.FlushAsync());
            var migrated = (await client.GetLfProfilesAsync(1))!;
            Assert.Equal(40, migrated.Cards.Length);
            Assert.Equal(5, migrated.SelectedIndex);
            Assert.All(legacy.Zip(migrated.Cards), pair => Assert.True(pair.First.SameAs(pair.Second)));
            Assert.All(rows.Select((row, i) => (row, i)), item => Assert.Same(item.row, list.Cards[item.i]));
            Assert.Same(list, editor.LfCardSection);
            Assert.Equal("40", list.CountLabel);
            Assert.True(list.CanAdd);

            list.Cards[0].FrequencyKHz = 134.2m;
            list.SelectedCard = list.Cards[35];
            var selectedEditor = list.SelectedCard;
            list.MoveItem(5, 39);
            list.CommitOrder();
            list.Cards[2].RemoveCommand.Execute(null);
            var expected = editor.LfProfiles.Cards.Select(row => row.Lf!).ToArray();
            Assert.True(await editor.FlushAsync());
            await editor.LfProfiles.LoadAsync();
            var restored = (await client.GetLfProfilesAsync(1))!;
            Assert.Equal(39, restored.Cards.Length);
            Assert.Equal(38, restored.SelectedIndex);
            Assert.Equal(134200, restored.Cards[0].EffectiveFrequencyHz);
            Assert.All(expected.Zip(restored.Cards), pair => Assert.True(pair.First.SameAs(pair.Second)));
            Assert.Same(selectedEditor, list.SelectedCard);
            Assert.DoesNotContain(transport.Requests, command => command is Command.LfSetCycle or Command.LfSetCycleMode or Command.LfSelectProfile);
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public async Task FailedLfMigrationRetainsPendingCardsAndCanBeRetried()
    {
        var transport = new ProfileTransport { FailLfPage = 0 };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, false, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        var legacy = Enumerable.Range(0, 8).Select(Lf).ToArray();
        await bank.LoadAsync(legacy, 7);
        bank.Add(new CardSave { Tag = Lf(8).Type, Uid = Lf(8).Id });
        var pending = bank.Cards.ToArray();
        Assert.False(await bank.SavePendingAsync());
        Assert.True(bank.IsDirty);
        Assert.False(bank.HasStoredList);
        Assert.NotNull(bank.LastSaveError);
        Assert.Equal(pending, bank.Cards);
        Assert.Null(await client.GetLfProfilesAsync(1));
        transport.FailLfPage = -1;
        Assert.True(await bank.SavePendingAsync());
        var restored = (await client.GetLfProfilesAsync(1))!;
        Assert.Equal(9, restored.Cards.Length);
        Assert.Equal(7, restored.SelectedIndex);
        Assert.All(legacy.Zip(restored.Cards), pair => Assert.True(pair.First.SameAs(pair.Second)));
        Assert.Equal(pending, bank.Cards);
    }

    [Fact]
    public async Task UnsupportedFirmwareKeepsTheLegacyLfSection()
    {
        var transport = new ProfileTransport { Supported = false };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), new SlotInfo { Index = 1 },
            () => { }, _ => { });
        await editor.LfProfiles.LoadAsync();
        Assert.Same(editor.LfCards, editor.LfCardSection);
        Assert.DoesNotContain(Command.LfGetSlotProfiles, transport.Requests);
    }

    [Fact]
    public async Task EditorReordersSavesReloadsAndManuallySelectsLargeList()
    {
        var transport = new ProfileTransport();
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, false, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.True(bank.Supported);
        Assert.Equal(300, bank.Cards.Count);
        Assert.True(bank.Cards[299].IsActive);
        bank.MoveItem(299, 0);
        Assert.True(await bank.SavePendingAsync());
        Assert.Equal(0, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        bank.Cards[0].FrequencyKHz = 144.4m;
        Assert.True(bank.IsDirty);
        await ((ReactiveCommand<RxVoid, RxVoid>)bank.ReloadCommand).Execute();
        Assert.False(bank.IsDirty);
        Assert.Equal(120.299m, bank.Cards[0].FrequencyKHz);
        bank.Selected = bank.Cards[256];
        await ((ReactiveCommand<RxVoid, RxVoid>)bank.UseCommand).Execute();
        Assert.True(bank.Cards[256].IsActive);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        bank.Cards[0].FrequencyKHz = 140;
        await client.SelectLfProfileAsync(1, (await client.GetLfProfilesAsync(1))!.Revision, 0);
        Assert.False(await bank.SavePendingAsync());
        Assert.True(bank.IsDirty);
    }

    [Fact]
    public void LibraryExportSeparatesPhysicalPagesAndUltralightMetadata()
    {
        var source = new CardSave { Tag = TagSpecificType.Ntag216, Uid = [4, 1, 2, 3, 4, 5, 6] };
        source.Extra.UltralightCounters.Add(0x123456);
        source.Extra.UltralightSignature = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var compact = HfCompactCodec.FromCardSave(source);
        var exported = StoredCardLists.ToCardSave(compact);
        Assert.Equal(231, exported.Data.Count);
        Assert.Equal(source.Extra.UltralightCounters, exported.Extra.UltralightCounters);
        Assert.Equal(source.Extra.UltralightSignature, exported.Extra.UltralightSignature);
        Assert.Equal(HfCompactCodec.Encode(compact), HfCompactCodec.Encode(HfCompactCodec.FromCardSave(exported)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreflightRejectsProvenShortageBeforeUploadingRecords(bool hf)
    {
        var transport = new ProfileTransport { NearlyFull = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var error = await Assert.ThrowsAsync<ChameleonException>(() => hf
            ? client.SetHfProfilesAsync(1, new HfCardList([Hf(1)]))
            : client.SetLfProfilesAsync(1, new LfCardList([Lf(1)])));
        Assert.Equal(Status.FlashFull, error.Status);
        Assert.DoesNotContain(transport.Requests, command => command is Command.HfWriteProfile or Command.HfSetSlotProfiles or Command.LfSetSlotProfiles);
    }

    [Fact]
    public async Task StorageStatsFailureDoesNotBlockProfileSavesOrBackupImport()
    {
        var transport = new ProfileTransport { FailStorageStats = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        await DeviceBackupService.ImportToDeviceAsync(client, Backup());
        Assert.Single((await client.GetHfProfilesAsync(1))!.Cards);
        Assert.Equal(300, (await client.GetLfProfilesAsync(1))!.Cards.Length);

        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, true, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.True(bank.Supported);
        Assert.Single(bank.Cards);
        bank.Add(StoredCardLists.ToCardSave(Hf(1).Card));
        Assert.True(await bank.SavePendingAsync());
        Assert.Null(bank.LastSaveError);
        Assert.Equal(2, (await client.GetHfProfilesAsync(1))!.Cards.Length);
        Assert.Contains(Command.GetStorageStats, transport.Requests);
    }

    [Fact]
    public async Task LargeLfListUsesPagesAndPersistsExplicitSelection()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var original = new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299);
        await client.SetLfProfilesAsync(1, original);
        var restored = (await client.GetLfProfilesAsync(1))!;
        Assert.Equal(300, restored.Cards.Length);
        Assert.Equal(299, restored.SelectedIndex);
        Assert.Equal(1u, restored.Revision);
        Assert.All(original.Cards.Zip(restored.Cards), pair => Assert.True(pair.First.SameAs(pair.Second)));
        await client.SelectLfProfileAsync(1, restored.Revision, 256);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(256, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(new CardProfilePosition(256, 300, false, 2), await client.GetLfProfilePositionAsync(1));
        Assert.DoesNotContain(device.Requests, command => command is Command.LfSetCycle or Command.LfSetCycleMode);
    }

    [Fact]
    public async Task MixedHfListAndFull4kProfileRoundTripInChunks()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var cards = Enumerable.Range(0, 70).Select(Hf).ToArray();
        var full = HfCompactCodec.FromCardSave(new CardSave
        {
            Tag = TagSpecificType.Mifare4096, Uid = [4, 3, 2, 1], Ats = new byte[255],
            Data = Enumerable.Range(0, 256).Select(index => Enumerable.Repeat((byte)(index + 1), 16).ToArray()).ToList(),
        });
        cards[69] = new StoredHfCard(0, full);
        await client.SetHfProfilesAsync(1, new HfCardList(cards, 69));
        var restored = (await client.GetHfProfilesAsync(1))!;
        Assert.Equal(70, restored.Cards.Length);
        Assert.Equal(69, restored.SelectedIndex);
        Assert.True(device.MaxUploadChunks >= 5);
        for (var i = 0; i < cards.Length; i++)
            Assert.Equal(HfCompactCodec.Encode(cards[i].Card), HfCompactCodec.Encode(restored.Cards[i].Card));
        var uploaded = device.Uploads;
        var imported = new HfCardList(cards.Reverse().Select(card => card.AsNewRecord()).ToArray());
        await client.SetHfProfilesAsync(1, StoredCardLists.ReuseHfRecords(imported, restored));
        Assert.Equal(uploaded, device.Uploads);
        var reordered = (await client.GetHfProfilesAsync(1))!;
        await client.SelectHfProfileAsync(1, reordered.Revision, 32);
        Assert.Equal(32, (await client.GetHfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(70, (await client.GetHfProfilesSummaryAsync())![0].Count);
    }

    [Fact]
    public async Task FailedSaveDiscardsStagingAndKeepsPreviousCommittedList()
    {
        var device = new ProfileTransport();
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        await client.SetLfProfilesAsync(1, new LfCardList(Enumerable.Range(0, 70).Select(Lf).ToArray(), 66));
        device.FailLfPage = 32;
        var replacement = new LfCardList(Enumerable.Range(0, 120).Select(index => Lf(index + 400)).ToArray(), 119, 1);
        var failure = await Assert.ThrowsAsync<ChameleonException>(() => client.SetLfProfilesAsync(1, replacement));
        Assert.Equal(Status.FlashFull, failure.Status);
        var current = (await client.GetLfProfilesAsync(1))!;
        Assert.Equal(70, current.Cards.Length);
        Assert.Equal(66, current.SelectedIndex);
        Assert.True(device.Discards >= 3);
        device.FailLfPage = -1;
        await client.SetLfProfilesAsync(1, replacement);
        Assert.Equal(120, (await client.GetLfProfilesAsync(1))!.Cards.Length);
        await Assert.ThrowsAsync<ChameleonException>(() => client.SelectLfProfileAsync(1, 1, 0));
        Assert.Equal(119, (await client.GetLfProfilesAsync(1))!.SelectedIndex);
    }

    [Fact]
    public async Task OlderFirmwareGetsCapabilityFallbackAndBackupRejectionBeforeWrites()
    {
        var device = new ProfileTransport { Supported = false };
        await using var connection = new ChameleonConnection(device);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        Assert.Null(await client.GetHfProfilesAsync(1));
        Assert.Null(await client.GetLfProfilesAsync(1));
        await Assert.ThrowsAsync<NotSupportedException>(() => DeviceBackupService.ImportToDeviceAsync(client, Backup()));
        Assert.All(device.Requests, command => Assert.Equal(Command.GetDeviceCapabilities, command));
    }

    [Fact]
    public void BackupPreservesAllProfilesAndReadsVersionOne()
    {
        var backup = Backup();
        var restored = DeviceBackup.FromBytes(backup.ToBytes());
        Assert.Equal(299, restored.Slots[0].LfProfiles!.SelectedIndex);
        Assert.Equal(300, restored.Slots[0].LfProfiles!.Cards.Length);
        Assert.Equal(HfCompactCodec.Encode(backup.Slots[0].HfProfiles!.Cards[0].Card),
            HfCompactCodec.Encode(restored.Slots[0].HfProfiles!.Cards[0].Card));
        var old = backup.ToJson();
        old["version"] = 1;
        foreach (var slot in old["slots"]!.AsArray())
        {
            slot!.AsObject().Remove("hfProfiles"); slot.AsObject().Remove("lfProfiles");
        }
        Assert.Null(DeviceBackup.FromJson(old).Slots[0].HfProfiles);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RuntimePositionRefreshHighlightsTheNextCardWhileFieldIsActive(bool hf)
    {
        var transport = new ProfileTransport { SupportsMode = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var sw = CardSwitchSettings.Default(hf) with { Mode = CardSwitchMode.WhilePresent };
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([Hf(0), Hf(1)], Switch: sw));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0), Lf(1)], Switch: sw));
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        var rows = bank.Cards.ToArray();
        Assert.Same(rows[0], bank.ActiveCard);

        typeof(DeviceService).GetProperty(nameof(DeviceService.LiveState))!.SetValue(device,
            new DeviceState(1, DeviceMode.Tag, true, new BatteryInfo(3800, 65), 1, null));
        transport.RuntimeIndex = 1;
        transport.Requests.Clear();
        await bank.RefreshRuntimePositionAsync();

        Assert.Same(rows[1], bank.ActiveCard);
        Assert.True(rows[1].IsActive);
        Assert.False(rows[0].IsActive);
        Assert.Equal(rows, bank.Cards.ToArray());
        Assert.False(bank.IsDirty);
        Assert.Equal(new[] { Command.GetActiveSlot, hf ? Command.HfGetProfilePosition : Command.LfGetProfilePosition }, transport.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchModesPersistAcrossSaveAndBackupRoundTrip(bool hf)
    {
        var transport = new ProfileTransport { SupportsMode = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var sw = hf
            ? new CardSwitchSettings(CardSwitchMode.WhilePresent, 25, 6)
            : new CardSwitchSettings(CardSwitchMode.WhilePresent, 4, 12);
        if (hf) await client.SetHfProfilesAsync(1, new HfCardList([Hf(0), Hf(1)], 0, Switch: sw));
        else await client.SetLfProfilesAsync(1, new LfCardList([Lf(0), Lf(1)], 0, Switch: sw));

        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, hf, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.True(bank.SupportsSwitchMode);
        Assert.True(bank.ShowSwitchMode);
        Assert.True(bank.ModeWhilePresent);
        Assert.True(bank.ShowSwitchTiming);
        if (hf) Assert.Equal(2.5m, bank.DwellSeconds);
        else Assert.Equal(4, bank.Bursts);
        Assert.Equal(hf ? 0.6m : 1.2m, bank.SilenceSeconds);

        // Mode-only change writes via SetProfileMode without rewriting pages
        bank.ModeManual = true;
        Assert.True(bank.IsDirty);
        var pageWritesBefore = transport.Requests.Count(c => c is Command.HfSetSlotProfiles or Command.LfSetSlotProfiles);
        Assert.True(await bank.SavePendingAsync());
        var pageWritesAfter = transport.Requests.Count(c => c is Command.HfSetSlotProfiles or Command.LfSetSlotProfiles);
        Assert.Equal(pageWritesBefore, pageWritesAfter);
        Assert.True(bank.ModeManual);
        Assert.False(bank.ShowSwitchTiming);

        // Backup round-trip preserves switch settings
        var backup = new DeviceBackup(DateTimeOffset.UtcNow, "test", DeviceModel.Ultra, "dev", 1, DeviceMode.Tag,
            new DeviceSettingsBackup(AnimationMode.Symmetric, 30, ButtonPressFunction.NextSlot, ButtonPressFunction.PrevSlot,
                ButtonPressFunction.Battery, ButtonPressFunction.FieldGen),
            [new SlotContent(1, null, null, SlotEmulatorSettings.None, null,
                hf ? new HfCardList([Hf(0), Hf(1)], 1, Switch: sw) : null,
                hf ? null : new LfCardList([Lf(0), Lf(1)], 1, Switch: sw))]);
        var restored = DeviceBackup.FromBytes(backup.ToBytes());
        var restoredSw = hf ? restored.Slots[0].HfProfiles!.Switch : restored.Slots[0].LfProfiles!.Switch;
        Assert.Equal(sw, restoredSw);
    }

    [Fact]
    public async Task SlotEditorSyncsSideAndEmulatorKindWhenProfileListChanges()
    {
        var transport = new ProfileTransport { SupportsMode = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        typeof(DeviceService).GetProperty(nameof(DeviceService.DeviceInfo))!.SetValue(device, new DeviceInfo
        {
            FirmwareVersion = "2.5",
            GitVersion = "2.5.56-cl.dev.1",
            Model = DeviceModel.Ultra,
            ChipId = "0000",
            Address = "00:00:00:00:00:00",
        });
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), new SlotInfo { Index = 1 },
            () => { }, _ => { }) { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            await editor.HfProfiles.LoadAsync();
            await editor.LfProfiles.LoadAsync();
            Assert.False(editor.HasAnyCard);
            Assert.False(editor.ShowMfcSettings);

            // Adding a MIFARE Classic card updates Hf side, HasAnyCard, and ShowMfcSettings
            editor.HfProfiles.Add(StoredCardLists.ToCardSave(Hf(0).Card));
            Assert.True(editor.HasAnyCard);
            Assert.True(editor.Hf.HasCard);
            Assert.True(editor.ShowMfcSettings);
            Assert.False(editor.ShowUlSettings);
            Assert.True(await editor.FlushAsync());

            // Removing the last card clears Hf side, HasAnyCard, and emulator settings
            editor.HfProfiles.Remove(editor.HfProfiles.Cards[0]);
            Assert.False(editor.HasAnyCard);
            Assert.False(editor.Hf.HasCard);
            Assert.False(editor.ShowMfcSettings);
            Assert.True(await editor.FlushAsync());
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public void ImportUsesSelectedLegacySettingsAndReusesMatchingCardData()
    {
        var first = Hf(0);
        var second = Hf(2);
        var ul = Hf(1);
        var mf1 = HfCompactCodec.ReadMf1Settings(second.Card) with { WriteMode = EmulatorWriteMode.Shadow, StaticNonce = 0x12345678 };
        var mf0 = new Mf0EmulatorSettings(true, EmulatorWriteMode.Denied, true);
        var source = new HfCardList([first, ul with { Card = HfCompactCodec.WithMf0Settings(ul.Card, mf0) },
            second with { Card = HfCompactCodec.WithMf1Settings(second.Card, mf1) }], 2);
        var target = new HfCardList(source.Cards.Select((card, index) =>
            new StoredHfCard((ushort)(16 + index), HfCompactCodec.WithoutEmulatorSettings(card.Card))).ToArray())
            { Emulator = SlotEmulatorSettings.None };
        var imported = StoredCardLists.ReuseHfRecords(source, target);
        Assert.Equal(new SlotEmulatorSettings(mf1, mf0), imported.Emulator);
        Assert.Equal(new ushort[] { 16, 17, 18 }, imported.Cards.Select(card => card.Key));

        var backup = Backup();
        var slot = backup.Slots[0] with { Emulator = imported.Emulator!, HfProfiles = imported };
        var restored = DeviceBackup.FromBytes((backup with { Slots = [slot] }).ToBytes()).Slots[0];
        Assert.Equal(imported.Emulator, restored.HfProfiles!.Emulator);
        Assert.Equal(imported.Emulator, restored.Emulator);
        Assert.Equal(2, restored.HfProfiles.SelectedIndex);
    }

    [Fact]
    public async Task SharedEmulatorSettingsChangeWithoutReadingOrWritingCards()
    {
        var transport = new ProfileTransport { SharedSettings = [3, 0, 32, 0, 1, 2, 3, 4] };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        await client.SetHfProfilesAsync(1, new HfCardList(Enumerable.Range(0, 20).Select(Hf).ToArray()));
        var original = await client.GetHfProfileIndexAsync(1);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 };
        var editor = new SlotEditorViewModel(device, library, info, () => { }, _ => { })
            { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            await editor.HfProfiles.LoadAsync();
            await Assert.IsType<ProfileSlotCardViewModel>(editor.HfCardSection.SelectedCard).WaitForMatchAsync();
            Assert.Single(editor.HfProfiles.Cards, row => row.HasData);
            transport.Requests.Clear();
            editor.MfcWriteMode = EmulatorWriteMode.Denied;
            editor.UlWriteMode = EmulatorWriteMode.Deceive;
            Assert.True(await editor.FlushAsync());
            Assert.Contains(Command.Mf1SetSlotEmulatorConfig, transport.Requests);
            Assert.Contains(Command.Mf0NtagSetSlotEmulatorConfig, transport.Requests);
            Assert.DoesNotContain(transport.Requests, cmd => cmd is Command.HfReadProfile or Command.HfWriteProfile
                or Command.HfSetSlotProfiles or Command.HfSetProfileMeta);
            var saved = await client.GetHfProfileIndexAsync(1);
            Assert.Equal(original!.Revision, saved!.Revision);
            Assert.Equal(original.Cards.Select(card => card.Key), saved.Cards.Select(card => card.Key));
            Assert.Equal(EmulatorWriteMode.Denied, saved.Emulator!.Mf1!.WriteMode);
            Assert.Equal(EmulatorWriteMode.Deceive, saved.Emulator.Mf0!.WriteMode);
            await editor.HfProfiles.LoadAsync();
            Assert.Equal(EmulatorWriteMode.Denied, editor.MfcWriteMode);
            Assert.Equal(EmulatorWriteMode.Deceive, editor.UlWriteMode);
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public async Task SlotEditorShowsBothMfcAndUlSettingsWhenBothFamiliesPresent()
    {
        var transport = new ProfileTransport { SupportsMode = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        typeof(DeviceService).GetProperty(nameof(DeviceService.DeviceInfo))!.SetValue(device, new DeviceInfo
        {
            FirmwareVersion = "2.5",
            GitVersion = "2.5.56-cl.dev.1",
            Model = DeviceModel.Ultra,
            ChipId = "0000",
            Address = "00:00:00:00:00:00",
        });
        var editor = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()), new SlotInfo { Index = 1 },
            () => { }, _ => { }) { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            await editor.HfProfiles.LoadAsync();
            await editor.LfProfiles.LoadAsync();

            // Add MIFARE Classic (active) and NTAG216 (inactive): both settings panels must be visible.
            editor.HfProfiles.Add(StoredCardLists.ToCardSave(Hf(0).Card));
            editor.HfProfiles.Add(StoredCardLists.ToCardSave(Hf(1).Card));
            Assert.True(editor.ShowMfcSettings);
            Assert.True(editor.ShowUlSettings);
            Assert.True(await editor.FlushAsync());

            // Editing Ultralight settings while MIFARE Classic is active saves to the NTAG profile record.
            Assert.False(editor.HfProfiles.SwitchModePaused);
            editor.UlUidMagic = true;
            editor.UlDetection = true;
            Assert.True(editor.HfProfiles.SwitchModePaused);
            editor.UlWriteMode = EmulatorWriteMode.Denied;
            Assert.True(await editor.FlushAsync());

            var savedList = await client.GetHfProfilesAsync(1);
            Assert.NotNull(savedList);
            var ntagSettings = HfCompactCodec.ReadMf0Settings(savedList!.Cards[1].Card);
            Assert.True(ntagSettings.UidMagic);
            Assert.True(ntagSettings.Detection);
            Assert.Equal(EmulatorWriteMode.Denied, ntagSettings.WriteMode);

            // Reopening the slot restores both MIFARE and Ultralight settings and paused cycling state.
            var reopened = new SlotEditorViewModel(device, new CardLibrary(new MemoryKeyValueStore()),
                new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 }, () => { }, _ => { })
                { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
            try
            {
                await reopened.HfProfiles.LoadAsync();
                Assert.True(reopened.ShowMfcSettings);
                Assert.True(reopened.ShowUlSettings);
                Assert.True(reopened.UlUidMagic);
                Assert.True(reopened.UlDetection);
                Assert.True(reopened.HfProfiles.SwitchModePaused);
                Assert.Equal(EmulatorWriteMode.Denied, reopened.UlWriteMode);
            }
            finally { reopened.Abandon(); }

            // Disabling detection unpauses card switching; enabling MIFARE nonce collection pauses it again.
            editor.UlDetection = false;
            Assert.False(editor.HfProfiles.SwitchModePaused);
            editor.MfcDetection = true;
            Assert.True(editor.HfProfiles.SwitchModePaused);

            // Removing the MIFARE Classic card hides MIFARE settings and unpauses switching when UL detection is off.
            editor.HfProfiles.Remove(editor.HfProfiles.Cards[0]);
            Assert.False(editor.ShowMfcSettings);
            Assert.True(editor.ShowUlSettings);
            Assert.False(editor.HfProfiles.SwitchModePaused);
            Assert.True(await editor.FlushAsync());

            // Older firmware (before 2.5.56-cl.dev.1 / 2.5.57-cl) does not pause HF cycling on detection.
            var oldInfo = new DeviceInfo
            {
                FirmwareVersion = "2.5", GitVersion = "2.5.56-cl",
                Model = DeviceModel.Ultra, ChipId = "0000", Address = "00:00:00:00:00:00",
            };
            Assert.False(oldInfo.SupportsDetectionCyclingPause);
            Assert.True((oldInfo with { GitVersion = "2.5.56-cl.dev.1" }).SupportsDetectionCyclingPause);
            Assert.True((oldInfo with { GitVersion = "2.5.57-cl" }).SupportsDetectionCyclingPause);
            typeof(DeviceService).GetProperty(nameof(DeviceService.DeviceInfo))!.SetValue(device, oldInfo);
            editor.UlDetection = true;
            Assert.False(editor.HfProfiles.SwitchModePaused);
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public async Task AddingLfProfileCardToEmptySlotNeverTriggersLegacyLfSetSlotCycle()
    {
        var transport = new ProfileTransport { SupportsMode = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var library = new CardLibrary(new MemoryKeyValueStore());
        var saved = new CardSave { Tag = Lf(0).Type, Uid = Lf(0).Id, Name = "Office LF" };
        await library.AddAsync(saved);
        var editor = new SlotEditorViewModel(device, library, new SlotInfo { Index = 1 },
            () => { }, _ => { }) { PostToUi = action => action(), AutoSaveDelay = TimeSpan.FromHours(1) };
        try
        {
            editor.SetLfCapabilities([
                (ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle,
                (ushort)Command.LfSetSlotCycle, (ushort)Command.LfSetSlotCycleMode,
                (ushort)Command.LfSetSlotFreq, (ushort)Command.LfSetCycleMode,
                (ushort)Command.LfGetCycleMode, (ushort)Command.LfSetFrequency,
                (ushort)Command.LfGetFrequency,
            ]);
            await editor.HfProfiles.LoadAsync();
            await editor.LfProfiles.LoadAsync();

            editor.LfProfiles.Add(saved);
            // Simulate async library match finishing after SyncSideFromProfiles resets _refreshingLive.
            editor.Lf.OnLibraryChanged();

            Assert.False(editor.LfCards.IsDirty);
            Assert.True(await editor.FlushAsync());
            Assert.Null(editor.WriteError);
            Assert.DoesNotContain(transport.Requests, c => c is Command.LfSetSlotCycle or Command.LfSetCycle);
            Assert.Single((await client.GetLfProfilesAsync(1))!.Cards);
        }
        finally { editor.Abandon(); }
    }

    [Fact]
    public async Task MetadataGuidMatchingSkipsContentFallbackAndAssignsMissingGuids()
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var library = new CardLibrary(new MemoryKeyValueStore());

        // Card saved in local library with its own GUID
        var libCard = new CardSave
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Library Card",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x11, 0x22, 0x33, 0x44],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };
        await library.AddAsync(libCard);

        // Card on device with identical UID/content, DIFFERENT GUID, and its own stored name
        var otherGuid = Guid.NewGuid();
        var otherCompact = HfCompactCodec.FromCardSave(libCard);
        var invalidIdCard = new CardSave
        {
            Id = "not-a-valid-guid",
            Name = "Auto Assigned GUID",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0xAA, 0xBB, 0xCC, 0xDD],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };
        await client.SetHfProfilesAsync(1, new HfCardList([
            new StoredHfCard(0, otherCompact, new ProfileMetadata(otherGuid, "Device Stored Name")),
            new StoredHfCard(0, HfCompactCodec.FromCardSave(libCard), ProfileMetadata.FromCard(libCard)),
        ]));

        var bank = new StoredProfilesViewModel(device, 1, true, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();
        Assert.True(bank.SupportsProfileMeta);
        Assert.Equal(2, bank.Cards.Count);
        Assert.Equal(otherGuid, bank.Cards[0].Meta?.CardId);
        Assert.Equal("Device Stored Name", bank.Cards[0].Meta?.Name);

        var side = new SlotSideViewModel(TagSenseType.Hf, new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 },
            library, false, () => { }, _ => { }, _ => Task.CompletedTask, _ => { });
        var list = new ProfileSlotListViewModel(bank, side, library, _ => { }, () => { });
        var row0 = Assert.IsType<ProfileSlotCardViewModel>(list.Cards[0]);
        var row1 = Assert.IsType<ProfileSlotCardViewModel>(list.Cards[1]);
        await row0.WaitForMatchAsync();
        await row1.WaitForMatchAsync();

        // Card 0 has a GUID missing from library -> MUST NOT fallback-match libCard; shows Chameleon name
        Assert.False(row0.HasMatch);
        Assert.True(row0.IsUnknownCard);
        Assert.Equal("Device Stored Name", row0.Title);

        // Card 1 has libCard's GUID -> matches libCard by ID
        Assert.True(row1.HasMatch);
        Assert.Equal("Library Card", row1.Title);

        // Slot header names follow the exact same rule
        var slotInfo = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024 };
        await client.ReadHfProfileSummariesAsync([slotInfo]);
        var slotItem = new SlotItemViewModel(slotInfo, library);
        Assert.Equal("Device Stored Name  •  Library Card", slotItem.HfNames);
        Assert.Equal([
            new SlotCardNameItem("Device Stored Name", true, false),
            new SlotCardNameItem("Library Card", false, true),
        ], slotItem.HfCardItems);
        slotItem.SetActiveCardIndex(true, 1);
        Assert.Equal([
            new SlotCardNameItem("Device Stored Name", false, false),
            new SlotCardNameItem("Library Card", true, true),
        ], slotItem.HfCardItems);

        // Adding a card whose Id is not a GUID assigns a fresh non-empty GUID
        bank.Add(invalidIdCard);
        Assert.True(bank.Cards[2].Meta?.HasGuid == true);
        Assert.NotEqual(otherGuid, bank.Cards[2].Meta!.CardId);
        Assert.Equal("Auto Assigned GUID", bank.Cards[2].Meta!.Name);
        Assert.True(await bank.SavePendingAsync());
        var reloaded = (await client.GetHfProfilesAsync(1))!;
        Assert.Equal(3, reloaded.Cards.Length);
        Assert.Equal(bank.Cards[2].Meta!.CardId, reloaded.Cards[2].Meta?.CardId);
        Assert.Equal("Auto Assigned GUID", reloaded.Cards[2].Meta?.Name);
    }

    [Fact]
    public async Task ConcurrentEditsDuringSaveAndSelectKeepRevisionInSync()
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, true, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();

        var cardA = new CardSave { Id = Guid.NewGuid().ToString(), Name = "Card A", Tag = TagSpecificType.Mifare1024, Uid = [0x11, 0x22, 0x33, 0x44], Atqa = [0x04, 0x00], Sak = 0x08 };
        var cardB = new CardSave { Id = Guid.NewGuid().ToString(), Name = "Card B", Tag = TagSpecificType.Mifare1024, Uid = [0x55, 0x66, 0x77, 0x88], Atqa = [0x04, 0x00], Sak = 0x08 };
        var cardC = new CardSave { Id = Guid.NewGuid().ToString(), Name = "Card C", Tag = TagSpecificType.Mifare1024, Uid = [0x99, 0xAA, 0xBB, 0xCC], Atqa = [0x04, 0x00], Sak = 0x08 };

        // Simulate user adding Card B right while Save #1 (Card A) is committing on the device.
        var injectedB = false;
        transport.BeforeProcess = cmd =>
        {
            if (cmd == Command.HfSetSlotProfiles && !injectedB)
            {
                injectedB = true;
                bank.Add(cardB);
            }
        };
        bank.Add(cardA);
        Assert.True(await bank.SavePendingAsync());
        Assert.Null(bank.LastSaveError);
        Assert.False(bank.IsDirty);
        Assert.Equal(2, bank.Cards.Count);
        // Card A's storage key should have been adopted instead of re-uploaded on pass 2 (2 uploads total, not 3).
        Assert.Equal(2, transport.Uploads);

        // Simulate user adding Card C while UseCommand (SelectHfProfile) is in flight.
        var injectedC = false;
        transport.BeforeProcess = cmd =>
        {
            if (cmd == Command.HfSelectProfile && !injectedC)
            {
                injectedC = true;
                bank.Add(cardC);
            }
        };
        bank.Selected = bank.Cards[1];
        var useCmd = (ReactiveUI.IReactiveCommand)bank.UseCommand;
        var useDone = new TaskCompletionSource();
        using var sub = useCmd.IsExecuting.Subscribe(running => { if (!running && injectedC) useDone.TrySetResult(); });
        bank.UseCommand.Execute(null);
        await useDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(injectedC);
        Assert.True(bank.IsDirty);
        Assert.Equal(3, bank.Cards.Count);
        Assert.True(await bank.SavePendingAsync());
        Assert.Null(bank.LastSaveError);
        Assert.Equal(3, (await client.GetHfProfilesAsync(1))!.Cards.Length);
    }

    [Fact]
    public async Task PartialWriteFailureResyncsRevisionForRetry()
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true, FailNextMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);
        var device = new DeviceService([]);
        typeof(DeviceService).GetProperty(nameof(DeviceService.Client))!.SetValue(device, client);
        var bank = new StoredProfilesViewModel(device, 1, true, () => { }, _ => { }, () => Task.FromResult(true), () => { });
        await bank.LoadAsync();

        bank.Add(new CardSave { Id = Guid.NewGuid().ToString(), Name = "Retry Card", Tag = TagSpecificType.Mifare1024, Uid = [0x12, 0x34, 0x56, 0x78], Atqa = [0x04, 0x00], Sak = 0x08 });
        // First save fails at metadata after page write already advanced device revision.
        Assert.False(await bank.SavePendingAsync());
        Assert.NotNull(bank.LastSaveError);
        Assert.True(bank.IsDirty);

        // Retry succeeds without hitting a stale revision conflict.
        Assert.True(await bank.SavePendingAsync());
        Assert.Null(bank.LastSaveError);
        var reloaded = (await client.GetHfProfilesAsync(1))!;
        Assert.Single(reloaded.Cards);
        Assert.Equal("Retry Card", reloaded.Cards[0].Meta?.Name);
    }

    [Fact]
    public void SlotItemTypeLabelFollowsActiveCardAcrossProfilesAndLegacyCycles()
    {
        var hfInfo = new SlotInfo
        {
            Index = 1,
            HfType = TagSpecificType.Mifare1024,
            HfProfileCount = 35,
            HfProfileSelectedIndex = 0,
            HfProfileHeaders =
            [
                new HfProfileHeader(16, TagSpecificType.Mifare1024, [1, 2, 3, 4], [4, 0], 8, 1024, new ProfileMetadata(null, "Mifare")),
                new HfProfileHeader(17, TagSpecificType.Ntag216, [4, 1, 2, 3, 4, 5, 6], [0x44, 0], 0, 1024, new ProfileMetadata(null, "NTAG")),
            ],
            LfType = TagSpecificType.Em410x,
            LfFrequencyHz = LfFrequencies.DefaultHz,
            LfProfileCount = 2,
            LfProfileSelectedIndex = 0,
            LfProfileSummaries =
            [
                new LfProfileSummary(TagSpecificType.Em410x, [1, 2, 3, 4, 5], LfFrequencies.DefaultHz, new ProfileMetadata(null, "Office")),
                new LfProfileSummary(TagSpecificType.HidProx, new byte[13], 134200, new ProfileMetadata(null, "Gate")),
            ],
        };
        var item = new SlotItemViewModel(hfInfo);
        var changed = new List<string>();
        item.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

        Assert.Equal(TagSpecificType.Mifare1024, item.HfType);
        Assert.Equal(TagSpecificType.Mifare1024.DisplayName(), item.HfTypeLabel);
        Assert.Equal(TagSpecificType.Em410x, item.LfType);
        Assert.Equal(TagSpecificType.Em410x.DisplayName(), item.LfTypeLabel);

        item.SetActiveCardIndex(true, 1);
        Assert.Equal(TagSpecificType.Ntag216, item.HfType);
        Assert.Equal(TagSpecificType.Ntag216.DisplayName(), item.HfTypeLabel);
        Assert.Contains(nameof(SlotItemViewModel.HfTypeLabel), changed);
        Assert.Contains(nameof(SlotItemViewModel.HfType), changed);

        // Beyond first summary page: explicit active type keeps label accurate.
        item.SetActiveCardIndex(true, 34, TagSpecificType.Mifare4096);
        Assert.Equal(TagSpecificType.Mifare4096, item.HfType);
        Assert.Equal(TagSpecificType.Mifare4096.DisplayName(), item.HfTypeLabel);

        changed.Clear();
        item.SetActiveCardIndex(false, 1);
        Assert.Equal(TagSpecificType.HidProx, item.LfType);
        Assert.Equal($"{TagSpecificType.HidProx.DisplayName()} · {LfFrequencies.FormatKHz(134200)}", item.LfTypeLabel);
        Assert.Contains(nameof(SlotItemViewModel.LfTypeLabel), changed);
        Assert.Contains(nameof(SlotItemViewModel.LfType), changed);

        // Legacy LF cycle without profile summaries resolves type and frequency from extras.
        var legacyInfo = new SlotInfo
        {
            Index = 2,
            LfType = TagSpecificType.Em410x,
            LfFrequencyHz = LfFrequencies.DefaultHz,
            LfCycle = new LfCardCycle([new LfCycleCard(TagSpecificType.HidProx, new byte[13], 134200)]),
            LfCyclePosition = 0,
        };
        var legacyItem = new SlotItemViewModel(legacyInfo);
        Assert.Equal(TagSpecificType.Em410x.DisplayName(), legacyItem.LfTypeLabel);
        legacyItem.SetActiveCardIndex(false, 1);
        Assert.Equal(TagSpecificType.HidProx, legacyItem.LfType);
        Assert.Equal($"{TagSpecificType.HidProx.DisplayName()} · {LfFrequencies.FormatKHz(134200)}", legacyItem.LfTypeLabel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadCardToSlotReplacesStoredProfileListWithoutLegacyTagReset(bool hf)
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        if (hf)
            await client.SetHfProfilesAsync(1, new HfCardList([Hf(0), Hf(1)]));
        else
            await client.SetLfProfilesAsync(1, new LfCardList([Lf(0), Lf(1)]));

        transport.Requests.Clear();
        var replacement = hf
            ? new CardSave
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Mfkey32 Target",
                Tag = TagSpecificType.Mifare1024,
                Uid = [0x12, 0x34, 0x56, 0x78],
                Atqa = [0x04, 0x00],
                Sak = 0x08,
            }
            : new CardSave
            {
                Id = Guid.NewGuid().ToString(),
                Name = "Office Badge",
                Tag = TagSpecificType.Em410x,
                Uid = [0xAA, 0xBB, 0xCC, 0xDD, 0xEE],
            };

        await client.LoadCardToSlotAsync(replacement, 1);

        Assert.DoesNotContain(transport.Requests, c => c is Command.SetSlotTagType or Command.SetSlotDataDefault);
        if (hf)
        {
            var stored = (await client.GetHfProfilesAsync(1))!;
            var single = Assert.Single(stored.Cards);
            Assert.Equal(replacement.Uid, single.Card.Uid);
            Assert.Equal("Mfkey32 Target", single.Meta?.Name);
        }
        else
        {
            var stored = (await client.GetLfProfilesAsync(1))!;
            var single = Assert.Single(stored.Cards);
            Assert.Equal(replacement.Uid, single.Id);
            Assert.Equal("Office Badge", stored.Metadata?[0].Name);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Mfkey32SessionAppendsToProfileListPausesCyclingAndHonorsKeepToggle(bool keepCardInSlot)
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var existingCard = new CardSave
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Existing Card",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x01, 0x02, 0x03, 0x04],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };
        var cyclingMode = CardSwitchSettings.DefaultHf with { Mode = CardSwitchMode.PerField };
        await client.SetHfProfilesAsync(1, new HfCardList(
            [new StoredHfCard(0, HfCompactCodec.FromCardSave(existingCard), ProfileMetadata.FromCard(existingCard))],
            SelectedIndex: 0,
            Switch: cyclingMode));

        var targetCard = new CardSave
        {
            Id = Guid.NewGuid().ToString(),
            Name = "New Mfkey32 Card",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x12, 0x34, 0x56, 0x78],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };

        var slotInfo = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024, HfEnabled = true, HfNick = "Existing Card" };
        await client.ReadHfProfileSummariesAsync([slotInfo]);
        Assert.Null(await Mfkey32Session.FindCardInSlotsAsync(client, [slotInfo], targetCard));

        var session = new Mfkey32Session(client, targetCard);
        await session.PrepareSlotAsync(1, [slotInfo], keepCardInSlot: keepCardInSlot);

        Assert.True(session.CardAdded);
        var duringCapture = (await client.GetHfProfilesAsync(1))!;
        Assert.Equal(2, duringCapture.Cards.Length);
        Assert.Equal(1, duringCapture.SelectedIndex);
        Assert.Equal(existingCard.Uid, duringCapture.Cards[0].Card.Uid);
        Assert.Equal(targetCard.Uid, duringCapture.Cards[1].Card.Uid);
        Assert.Equal(CardSwitchMode.Manual, (await client.GetHfProfileModeAsync(1))!.Value.Settings.Mode);

        Assert.True(await session.RestoreAsync(removeAddedCard: true));

        Assert.Equal(CardSwitchMode.PerField, (await client.GetHfProfileModeAsync(1))!.Value.Settings.Mode);
        var afterRestore = (await client.GetHfProfilesAsync(1))!;
        if (keepCardInSlot)
        {
            Assert.Equal(2, afterRestore.Cards.Length);
            Assert.Equal(targetCard.Uid, afterRestore.Cards[1].Card.Uid);
        }
        else
        {
            var remaining = Assert.Single(afterRestore.Cards);
            Assert.Equal(existingCard.Uid, remaining.Card.Uid);
            Assert.Equal(0, afterRestore.SelectedIndex);
        }
    }

    [Fact]
    public async Task Mfkey32SessionFindsAndActivatesExistingCardInProfileListWithoutRemovingIt()
    {
        var transport = new ProfileTransport { SupportsMode = true, SupportsMeta = true };
        await using var connection = new ChameleonConnection(transport);
        await connection.OpenAsync();
        var client = new ChameleonClient(connection);

        var otherCard = new CardSave
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Other Card",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x01, 0x02, 0x03, 0x04],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };
        var targetCard = new CardSave
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Target Card",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x12, 0x34, 0x56, 0x78],
            Atqa = [0x04, 0x00],
            Sak = 0x08,
        };
        await client.SetHfProfilesAsync(1, new HfCardList(
            [
                new StoredHfCard(0, HfCompactCodec.FromCardSave(otherCard), ProfileMetadata.FromCard(otherCard)),
                new StoredHfCard(0, HfCompactCodec.FromCardSave(targetCard), ProfileMetadata.FromCard(targetCard)),
            ],
            SelectedIndex: 0,
            Switch: CardSwitchSettings.DefaultHf with { Mode = CardSwitchMode.WhilePresent }));

        var slotInfo = new SlotInfo { Index = 1, HfType = TagSpecificType.Mifare1024, HfEnabled = true, HfNick = "Other Card" };
        await client.ReadHfProfileSummariesAsync([slotInfo]);

        var match = await Mfkey32Session.FindCardInSlotsAsync(client, [slotInfo], targetCard);
        Assert.NotNull(match);
        Assert.Equal(1, match.Value.SlotIndex);
        Assert.Equal(1, match.Value.ProfileIndex);

        var session = new Mfkey32Session(client, targetCard);
        await session.PrepareSlotAsync(match.Value.SlotIndex, [slotInfo], existingProfileIndex: match.Value.ProfileIndex, keepCardInSlot: false);

        Assert.False(session.CardAdded);
        Assert.Equal(1, (await client.GetHfProfilesAsync(1))!.SelectedIndex);
        Assert.Equal(CardSwitchMode.Manual, (await client.GetHfProfileModeAsync(1))!.Value.Settings.Mode);

        Assert.True(await session.RestoreAsync(removeAddedCard: true));

        Assert.Equal(CardSwitchMode.WhilePresent, (await client.GetHfProfileModeAsync(1))!.Value.Settings.Mode);
        Assert.Equal(2, (await client.GetHfProfilesAsync(1))!.Cards.Length);
    }

    private static DeviceBackup Backup() => new(DateTimeOffset.UtcNow, "test", DeviceModel.Ultra, "dev", 1, DeviceMode.Tag,
        new DeviceSettingsBackup(AnimationMode.Symmetric, 30, ButtonPressFunction.NextSlot, ButtonPressFunction.PrevSlot,
            ButtonPressFunction.Battery, ButtonPressFunction.FieldGen),
        [new SlotContent(1, null, null, SlotEmulatorSettings.None, null, new HfCardList([Hf(0)]),
            new LfCardList(Enumerable.Range(0, 300).Select(Lf).ToArray(), 299))]);

    private sealed class ProfileTransport : ITransport
    {
        private readonly Channel<byte[]> _responses = Channel.CreateUnbounded<byte[]>();
        private readonly Dictionary<ushort, byte[]> _hfRecords = [];
        private readonly Dictionary<ushort, List<byte>> _uploads = [];
        private ushort[] _hf = [];
        private byte[][] _lf = [];
        private List<ushort> _pendingHf = [];
        private List<byte[]> _pendingLf = [];
        private uint _hfRevision, _lfRevision;
        private int _hfSelected, _lfSelected;
        private bool _hfStored, _lfStored;
        private CardSwitchSettings _hfSwitch = CardSwitchSettings.DefaultHf;
        private CardSwitchSettings _lfSwitch = CardSwitchSettings.DefaultLf;
        private ProfileMetadata[] _hfMeta = [];
        private ProfileMetadata[] _lfMeta = [];
        private List<ProfileMetadata> _pendingHfMeta = [];
        private List<ProfileMetadata> _pendingLfMeta = [];
        private ushort _nextKey = 16;
        private int _uploadChunks;
        public bool Supported { get; init; } = true;
        public bool SupportsMode { get; init; }
        public byte[]? SharedSettings { get; init; }
        public bool SupportsMeta { get; init; }
        public LfCycleCard? LegacyLfPrimary { get; init; }
        public LfCardCycle? LegacyLfCycle { get; init; }
        public int? RuntimeIndex { get; set; }
        public bool FailNextMeta { get; set; }
        public Action<Command>? BeforeProcess { get; set; }
        public int FailLfPage { get; set; } = -1;
        public int Uploads { get; private set; }
        public int MaxUploadChunks { get; private set; }
        public int Discards { get; private set; }
        public List<Command> Requests { get; } = [];
        public TransportKind Kind => TransportKind.Serial;
        public string DisplayName => "Manual profile test device";
        public bool IsConnected => true;
        public Task ConnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
        {
            var request = new FrameParser().Push(bytes).Single();
            Requests.Add(request.Command);
            BeforeProcess?.Invoke(request.Command);
            var (status, data) = Process(request.Command, request.Data);
            _responses.Writer.TryWrite(FrameCodec.Encode(request.Command, data, (ushort)status));
            return Task.CompletedTask;
        }
        private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
        private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
        private static void Put16(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), (ushort)value);
        public bool NearlyFull { get; init; }
        public bool FailStorageStats { get; init; }
        private (Status, byte[]) Process(Command command, byte[] data)
        {
            if (command is Command.SetSlotEnable or Command.SlotDataConfigSave or Command.SetSlotTagNick or Command.DeleteSlotTagNick
                or Command.DeleteSlotSenseType or Command.SetActiveSlot or Command.SetAnimationMode or Command.SetSleepTimeout
                or Command.SetButtonPressConfig or Command.SetLongButtonPressConfig or Command.SaveSettings or Command.ChangeDeviceMode
                or Command.SetSlotColor or Command.Mf1SetWriteMode or Command.Mf1SetDetectionEnable)
                return (Status.Success, []);
            if (command == Command.GetActiveSlot) return (Status.Success, [0]);
            if (command == Command.GetDeviceMode) return (Status.Success, [(byte)DeviceMode.Reader]);
            if (command == Command.Mf1GetEmulatorConfig) return (Status.Success, [0, 0, 0, 0, 0]);
            if (command == Command.GetDeviceCapabilities)
            {
                Command[] capabilities = Supported ? [Command.DiscardProfileStaging, Command.HfSelectProfile, Command.LfSelectProfile,
                    Command.HfGetProfilePosition, Command.LfGetProfilePosition, Command.HfGetProfilesSummary] : [];
                if (SharedSettings is not null)
                    capabilities = [.. capabilities, Command.Mf1GetSlotEmulatorConfig, Command.Mf1SetSlotEmulatorConfig,
                        Command.Mf0NtagSetSlotEmulatorConfig];
                if (Supported && SupportsMode)
                    capabilities = [.. capabilities, Command.HfSetProfileMode, Command.HfGetProfileMode, Command.LfSetProfileMode, Command.LfGetProfileMode];
                if (Supported && SupportsMeta)
                    capabilities = [.. capabilities, Command.HfGetProfileMeta, Command.HfSetProfileMeta, Command.LfGetProfileMeta, Command.LfSetProfileMeta];
                if (LegacyLfCycle is not null)
                    capabilities = [.. capabilities, Command.LfSetCycle, Command.LfGetCycle, Command.LfGetCyclePos,
                        Command.LfSetCycleMode, Command.LfGetCycleMode, Command.LfSetFrequency, Command.LfGetFrequency];
                if (NearlyFull || FailStorageStats) capabilities = [.. capabilities, Command.GetStorageStats];
                var result = new byte[capabilities.Length * 2];
                for (var i = 0; i < capabilities.Length; i++) Put16(result, i * 2, (int)capabilities[i]);
                return (Status.Success, result);
            }
            if (SharedSettings is { } settings)
            {
                if (command == Command.Mf1GetSlotEmulatorConfig && data.Length == 2 && data[1] == 1)
                    return (Status.Success, settings.ToArray());
                if (command == Command.Mf1SetSlotEmulatorConfig)
                {
                    if ((data[1] & 0x10) != 0) settings[1] = data[6];
                    return (Status.Success, []);
                }
                if (command == Command.Mf0NtagSetSlotEmulatorConfig)
                {
                    if ((data[1] & 4) != 0) settings[3] = (byte)((settings[3] & ~14) | data[4] << 1);
                    return (Status.Success, []);
                }
            }
            if (LegacyLfPrimary is { } primary && command == Command.Em410xGetEmuId) return (Status.Success, primary.Id);
            if (LegacyLfCycle is { } cycle)
            {
                if (command == Command.LfGetCycle) return (Status.Success, cycle.Encode());
                if (command == Command.LfGetCycleMode) return (Status.Success, cycle.EncodeMode());
                if (command == Command.LfGetFrequency) return (Status.Success, LfCardCycle.EncodeFrequencies(cycle.AllFrequenciesHz)[1..]);
                if (command == Command.LfGetCyclePos) return (Status.Success, [(byte)(RuntimeIndex ?? 0), (byte)(cycle.Extras.Length + 1), 0]);
            }
            if (command is Command.HfGetProfileMode or Command.LfGetProfileMode)
            {
                var hf = command == Command.HfGetProfileMode;
                var sw = hf ? _hfSwitch : _lfSwitch;
                var result = new byte[7];
                result[0] = (byte)sw.Mode; result[1] = (byte)sw.TimingPrimary; result[2] = (byte)sw.SilenceSteps;
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(3), hf ? _hfRevision : _lfRevision);
                return (Status.Success, result);
            }
            if (command is Command.HfSetProfileMode or Command.LfSetProfileMode)
            {
                var hf = command == Command.HfSetProfileMode;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                var sw = new CardSwitchSettings((CardSwitchMode)data[5], data[6], data[7]);
                if (!sw.IsValid(hf)) return (Status.ParErr, []);
                if (hf) { _hfSwitch = sw; _hfRevision++; }
                else { _lfSwitch = sw; _lfRevision++; }
                return (Status.Success, []);
            }
            if (command == Command.GetStorageStats)
            {
                if (FailStorageStats) return (Status.FlashReadFail, []);
                var result = new byte[DeviceStorageStats.WireSize];
                uint[] values = [171864, 8184, 171840, 0, 24, 24];
                for (var i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(i * 4), values[i]);
                return (Status.Success, result);
            }
            if (command is Command.HfGetProfilePosition or Command.LfGetProfilePosition)
            {
                var hf = command == Command.HfGetProfilePosition;
                var result = new byte[9];
                Put16(result, 0, RuntimeIndex ?? (hf ? _hfSelected : _lfSelected)); Put16(result, 2, hf ? _hf.Length : _lf.Length);
                result[4] = RuntimeIndex is null ? (byte)0 : (byte)1;
                BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(5), hf ? _hfRevision : _lfRevision);
                return (Status.Success, result);
            }
            if (command == Command.HfGetProfilesSummary)
            {
                var result = new byte[88];
                for (var slot = 0; slot < 8; slot++) result[slot * 11 + 2] = 2;
                Put16(result, 0, _hf.Length); Put16(result, 5, _hfSelected);
                return (Status.Success, result);
            }
            if (command is Command.HfGetProfileMeta or Command.LfGetProfileMeta)
            {
                var hf = command == Command.HfGetProfileMeta;
                var total = hf ? _hf.Length : _lf.Length;
                var storedMeta = hf ? _hfMeta : _lfMeta;
                var start = U16(data, 1);
                var count = Math.Min(data[3], total - start);
                var slice = Enumerable.Range(start, count)
                    .Select(i => i < storedMeta.Length ? storedMeta[i] : ProfileMetadata.Empty).ToArray();
                var packed = ProfileMetadata.EncodePage(slice);
                var result = new byte[9 + packed.Length];
                BinaryPrimitives.WriteUInt32BigEndian(result, hf ? _hfRevision : _lfRevision);
                Put16(result, 4, total); Put16(result, 6, start); result[8] = (byte)count;
                packed.CopyTo(result, 9);
                return (Status.Success, result);
            }
            if (command is Command.HfSetProfileMeta or Command.LfSetProfileMeta)
            {
                if (FailNextMeta) { FailNextMeta = false; return (Status.FlashWriteFail, []); }
                var hf = command == Command.HfSetProfileMeta;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                var total = U16(data, 5); var start = U16(data, 7); var count = data[9];
                if (start == 0) { if (hf) _pendingHfMeta = []; else _pendingLfMeta = []; }
                var entries = ProfileMetadata.DecodePage(data.AsSpan(10), count);
                if (hf) _pendingHfMeta.AddRange(entries); else _pendingLfMeta.AddRange(entries);
                if (start + count == total)
                {
                    if (hf) { _hfMeta = _pendingHfMeta.ToArray(); _hfRevision++; }
                    else { _lfMeta = _pendingLfMeta.ToArray(); _lfRevision++; }
                }
                return (Status.Success, []);
            }
            if (command == Command.DiscardProfileStaging)
            {
                Discards++; _pendingHf.Clear(); _pendingLf.Clear(); _uploads.Clear();
                foreach (var key in _hfRecords.Keys.Where(key => !_hf.Contains(key)).ToArray()) _hfRecords.Remove(key);
                return (Status.Success, []);
            }
            if (command is Command.HfGetSlotProfiles or Command.LfGetSlotProfiles)
            {
                var hf = command == Command.HfGetSlotProfiles;
                var total = hf ? _hf.Length : _lf.Length;
                var start = U16(data, 1);
                var count = Math.Min(data[3], total - start);
                var result = new byte[12 + count * 22];
                BinaryPrimitives.WriteUInt32BigEndian(result, hf ? _hfRevision : _lfRevision);
                Put16(result, 4, total); Put16(result, 6, hf ? _hfSelected : _lfSelected); Put16(result, 8, start);
                result[10] = (byte)((hf ? _hfStored : _lfStored) ? 2 : 0); result[11] = (byte)count;
                for (var i = 0; i < count; i++)
                {
                    if (!hf) { _lf[start + i].CopyTo(result, 12 + i * 22); continue; }
                    var key = _hf[start + i]; var card = HfCompactCodec.Decode(_hfRecords[key]);
                    var offset = 12 + i * 22;
                    Put16(result, offset, key); Put16(result, offset + 2, (int)card.Type); result[offset + 4] = (byte)card.Uid.Length;
                    card.Uid.CopyTo(result, offset + 5); card.Atqa.CopyTo(result, offset + 15); result[offset + 17] = card.Sak;
                    BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(offset + 18), (uint)(12 + _hfRecords[key].Length));
                }
                return (Status.Success, result);
            }
            if (command == Command.HfReadProfile)
            {
                var profile = _hfRecords[U16(data, 1)]; var count = U16(data, 5);
                var result = new byte[2 + count]; Put16(result, 0, profile.Length);
                profile.AsSpan(U16(data, 3), count).CopyTo(result.AsSpan(2));
                return (Status.Success, result);
            }
            if (command == Command.HfWriteProfile)
            {
                var key = U16(data, 1);
                if (key == 0) { key = _nextKey++; _uploads[key] = []; _uploadChunks = 0; Uploads++; }
                Assert.Equal(U16(data, 5), _uploads[key].Count);
                _uploads[key].AddRange(data[7..]);
                MaxUploadChunks = Math.Max(MaxUploadChunks, ++_uploadChunks);
                if (_uploads[key].Count == U16(data, 3))
                {
                    var encoded = new byte[(_uploads[key].Count + 3) & ~3]; _uploads[key].CopyTo(encoded);
                    _hfRecords[key] = encoded;
                }
                byte[] result = new byte[2]; Put16(result, 0, key); return (Status.Success, result);
            }
            if (command is Command.HfSetSlotProfiles or Command.LfSetSlotProfiles)
            {
                var hf = command == Command.HfSetSlotProfiles;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                var total = U16(data, 5); var selected = U16(data, 7); var start = U16(data, 9); var count = data[11];
                if (!hf && start == FailLfPage) return (Status.FlashFull, []);
                if (start == 0) { if (hf) _pendingHf = []; else _pendingLf = []; }
                for (var i = 0; i < count; i++)
                    if (hf) _pendingHf.Add(U16(data, 12 + i * 2)); else _pendingLf.Add(data.AsSpan(12 + i * 22, 22).ToArray());
                if (start + count == total)
                {
                    if (hf) { _hf = _pendingHf.ToArray(); _hfSelected = selected; _hfRevision++; _hfStored = true; }
                    else { _lf = _pendingLf.ToArray(); _lfSelected = selected; _lfRevision++; _lfStored = true; }
                }
                return (Status.Success, []);
            }
            if (command is Command.HfSelectProfile or Command.LfSelectProfile)
            {
                var hf = command == Command.HfSelectProfile;
                if (U32(data, 1) != (hf ? _hfRevision : _lfRevision)) return (Status.StateConflict, []);
                if (hf) { _hfSelected = U16(data, 5); _hfRevision++; }
                else { _lfSelected = U16(data, 5); _lfRevision++; }
                return (Status.Success, []);
            }
            throw new InvalidOperationException($"Unexpected command {command}");
        }
        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var data = await _responses.Reader.ReadAsync(ct); data.CopyTo(buffer); return data.Length;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
