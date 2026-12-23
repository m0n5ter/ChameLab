using System;
using System.Linq;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using ChameLab.ViewModels;
using Xunit;

namespace ChameLab.Tests;

public class LfSlotListTests
{
    private static CardSave Card(int value, TagSpecificType type = TagSpecificType.Em410x) => new()
    {
        Name = $"Door {value}", Tag = type, Uid = Convert.FromHexString(value.ToString("X10")),
    };

    private static CardSave ElectraCard(int value) => new()
    {
        Name = $"Gate {value}", Tag = TagSpecificType.Em410xElectra, Uid = Convert.FromHexString(value.ToString("X26")),
    };

    private static LfCycleCard Extra(int value) => new(TagSpecificType.Em410x, Card(value).Uid);

    private static (LfSlotListViewModel List, SlotSideViewModel Side, CardLibrary Library) Create(bool held = false, bool supported = true)
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, LfType = held ? TagSpecificType.Em410x : TagSpecificType.Undefined };
        var side = new SlotSideViewModel(TagSenseType.Lf, info, library, true, () => { }, _ => { }, _ => System.Threading.Tasks.Task.CompletedTask, _ => { });
        if (held) side.UidRead(TagSpecificType.Em410x, Card(1).Uid);
        var list = new LfSlotListViewModel(side, library, () => { }, _ => { });
        list.Load(supported, new LfCardCycle([]));
        return (list, side, library);
    }

    [Fact]
    public void AddsUpToEightAndUsesOneChooseButton()
    {
        var (list, side, _) = Create();
        Assert.Equal("Choose", list.ChooseLabel);
        for (var i = 1; i <= 9; i++) list.Add(Card(i));
        Assert.Equal(8, list.Cards.Count);
        Assert.False(list.CanAdd);
        Assert.Equal("Add", list.ChooseLabel);
        Assert.Equal(Card(1).Uid, side.CurrentCard().Uid);
        Assert.Equal(7, list.Cycle().Extras.Length);
        Assert.True(list.IsDirty);
    }

    [Fact]
    public void UidReadAfterLoadIsNotAnEdit()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var info = new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x };
        var side = new SlotSideViewModel(TagSenseType.Lf, info, library, true, () => { }, _ => { }, _ => System.Threading.Tasks.Task.CompletedTask, _ => { });
        var list = new LfSlotListViewModel(side, library, () => { }, _ => { });
        list.Load(true, new LfCardCycle([]));
        side.UidRead(TagSpecificType.Em410x, Card(1).Uid);
        list.RefreshPrimary();
        Assert.True(list.IsDirty);
        list.PrimaryUidRead(TagSpecificType.Em410x, Card(1).Uid);
        Assert.False(list.IsDirty);
    }

    [Fact]
    public void AllowsDistinctGuidsWithSameUidAndRefusesDuplicateGuidsAndIncompatibleCards()
    {
        var (list, _, _) = Create();
        var card = Card(1);
        list.Add(card);
        list.Add(card);
        list.Add(Card(1, TagSpecificType.Em410x64));
        list.Add(Card(2, TagSpecificType.HidProx));
        Assert.Equal(2, list.Cards.Count);
        Assert.False(list.CanChoose(card));
        Assert.True(list.CanChoose(Card(1)));
        Assert.False(list.CanChoose(Card(2, TagSpecificType.HidProx)));
    }

    [Fact]
    public void RemovingFirstPromotesNextAndRemovingLastClearsSlot()
    {
        var (list, side, _) = Create(held: true);
        list.Add(Card(2));
        list.Remove(list.Cards[0]);
        Assert.Equal(Card(2).Uid, side.CurrentCard().Uid);
        Assert.Empty(list.Cycle().Extras);
        list.Remove(list.Cards[0]);
        Assert.False(side.HasCard);
        Assert.True(side.IsDirty);
        Assert.False(list.HasCards);
        Assert.True(list.CanAdd);
        Assert.Equal("Choose", list.ChooseLabel);
    }

    [Fact]
    public void ReorderingChangesPrimaryAndWireOrderAndKeepsLedSetting()
    {
        var (list, side, _) = Create(held: true);
        list.Add(Card(2)); list.Add(Card(3));
        side.ColorMode = SlotColorMode.Custom;
        side.CustomColor = "#00FF00";
        list.Move(list.Cards[2], -2);
        Assert.Equal(Card(3).Uid, side.CurrentCard().Uid);
        Assert.Equal("02" + "0064" + "0000000001" + new string('0', 22) + "0064" + "0000000002" + new string('0', 22),
            Convert.ToHexString(list.Cycle().Encode()));
        Assert.Equal(SlotColorMode.Custom, side.ColorMode);
        Assert.Equal("#00FF00", side.CustomColor);
        Assert.True(list.CanReorder);
        Assert.Same(list.Cards, list.ReorderItems);
    }

    [Fact]
    public void ReturningToSavedOrderRestoresCleanPrimary()
    {
        var (list, side, _) = Create(held: true);
        list.Load(true, new LfCardCycle([Extra(2)]));
        list.Move(list.Cards[1], -1);
        Assert.True(list.IsDirty);
        Assert.True(side.IsDirty);
        list.Move(list.Cards[0], 1);
        Assert.False(list.IsDirty);
        Assert.False(side.IsDirty);
    }

    [Fact]
    public void DiscardRestoresDeletedAndReorderedCards()
    {
        var (list, side, _) = Create(held: true);
        list.Load(true, new LfCardCycle([Extra(2), Extra(3)]));
        list.Remove(list.Cards[0]);
        list.Move(list.Cards[1], -1);
        side.Discard(); list.Discard();
        Assert.Equal([1, 2, 3], list.Cards.Cast<LfSlotCardViewModel>().Select(c => (int)c.Card.Uid[^1]));
        Assert.Equal(Card(1).Uid, side.CurrentCard().Uid);
        Assert.False(list.IsDirty);
    }

    [Fact]
    public void LoadedIdsResolveToLinkedLibraryCardsAndRefreshAfterDeletion()
    {
        var (list, _, library) = Create(held: true);
        var second = Card(2);
        library.Add(second);
        list.Load(true, new LfCardCycle([Extra(2)]));
        Assert.False(list.Cards[0].HasMatch);
        Assert.True(list.Cards[1].HasMatch);
        Assert.Equal("Door 2", ((LfSlotCardViewModel)list.Cards[1]).Item.Name);
        library.Remove(second);
        list.OnLibraryChanged();
        Assert.False(list.Cards[1].HasMatch);
        Assert.Equal(second.Uid, ((LfSlotCardViewModel)list.Cards[1]).Card.Uid);
        Assert.False(list.IsDirty);
    }

    [Fact]
    public void OldFirmwareRemainsSingleCard()
    {
        var (list, _, _) = Create(supported: false);
        list.Add(Card(1)); list.Add(Card(2));
        Assert.Single(list.Cards);
        Assert.False(list.CanAdd);
    }

    [Fact]
    public void MixesAnyEmulatedLfTypes()
    {
        var (list, side, _) = Create();
        var viking = new CardSave { Name = "Viking", Tag = TagSpecificType.Viking, Uid = Convert.FromHexString("DEADBEEF") };
        var hid = new CardSave { Name = "HID", Tag = TagSpecificType.HidProx, Uid = new byte[13] };
        var idteck = new CardSave { Name = "IDTECK", Tag = TagSpecificType.Idteck, Uid = Convert.FromHexString("4944544BDEADBEEF") };
        var indala = new CardSave { Name = "Indala", Tag = TagSpecificType.Indala, Uid = Convert.FromHexString("A000000087AE90E1") };
        list.Add(viking); list.Add(hid); list.Add(Card(1)); list.Add(idteck); list.Add(indala);
        Assert.Equal(5, list.Cards.Count);
        Assert.Equal(TagSpecificType.Viking, side.Type);
        Assert.Equal([TagSpecificType.HidProx, TagSpecificType.Em410x, TagSpecificType.Idteck, TagSpecificType.Indala],
            list.Cycle().Extras.Select(c => c.Type));
        // A card whose data doesn't fit its type can't be cycled.
        Assert.False(list.CanChoose(new CardSave { Tag = TagSpecificType.HidProx, Uid = new byte[5] }));
    }

    [Fact]
    public void MovesOutsideListAreIgnored()
    {
        var (list, _, _) = Create();
        list.Add(Card(1));
        list.Move(list.Cards[0], -1);
        list.Move(list.Cards[0], 1);
        Assert.Single(list.Cards);
        Assert.False(list.CanReorder);
    }

    [Fact]
    public void DragUsesStableIdentityAndKeepsOrderUnsavedUntilSlotSave()
    {
        var (list, side, _) = Create(held: true);
        list.Load(true, new LfCardCycle([Extra(2), Extra(3)]));
        var row = list.Cards[2];
        var key = list.ReorderKey(row);
        list.MoveItem(2, 0);
        list.CommitOrder();
        Assert.Same(row, list.Cards[0]);
        Assert.Equal(key, list.ReorderKey(row));
        Assert.Equal(Card(3).Uid, side.CurrentCard().Uid);
        Assert.True(list.IsDirty);
    }

    [Fact]
    public void RequestsScrollOnlyForNewlyAddedCards()
    {
        var (list, _, _) = Create(held: true);
        Assert.Null(list.RevealCard);
        list.Load(true, new LfCardCycle([Extra(2)]));
        Assert.Null(list.RevealCard);
        list.Add(Card(3));
        var added = list.Cards[^1];
        Assert.Same(added, list.RevealCard);
        list.MoveItem(2, 0);
        Assert.Same(added, list.RevealCard);
        list.Remove(added);
        Assert.Null(list.RevealCard);
        list.Add(Card(4));
        Assert.Same(list.Cards[^1], list.RevealCard);
        list.Discard();
        Assert.Null(list.RevealCard);
    }

    [Fact]
    public void CycleModeEditsShowForListsAndValidateBeforeAutomaticWrites()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x }, () => { }, _ => { });
        editor.SetLfCapabilities([(ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle,
            (ushort)Command.LfSetCycleMode, (ushort)Command.LfGetCycleMode]);
        editor.Lf.UidRead(TagSpecificType.Em410x, Card(1).Uid);
        editor.LfCards.Load(true, new LfCardCycle([]));
        Assert.False(editor.ShowLfCycle);
        editor.LfCards.Load(true, new LfCardCycle([Extra(2)]));
        Assert.True(editor.ShowLfCycle);
        Assert.True(editor.CyclePerField);
        Assert.False(editor.ShowCycleTiming);
        Assert.False(editor.HasPendingChanges);

        // Timing only counts while it applies.
        editor.CycleBursts = 4;
        Assert.False(editor.HasPendingChanges);
        editor.CycleWhilePresent = true;
        Assert.False(editor.CyclePerField);
        Assert.True(editor.ShowCycleTiming);
        Assert.True(editor.HasPendingChanges);
        editor.CycleGapSeconds = 1.24m;
        Assert.Equal(1.2m, editor.CycleGapSeconds);
        editor.CycleGapSeconds = 4;
        Assert.Equal(3, editor.CycleGapSeconds);
        editor.CycleGapSeconds = -1;
        Assert.Equal(0, editor.CycleGapSeconds);
        editor.CycleBursts = 11;
        Assert.Equal(10, editor.CycleBursts);

        Assert.True(editor.HasPendingChanges);
    }

    [Fact]
    public void CycleModeIsHiddenOnFirmwareWithoutModes()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x }, () => { }, _ => { });
        editor.SetLfCapabilities([(ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle]);
        editor.Lf.UidRead(TagSpecificType.Em410x, Card(1).Uid);
        editor.LfCards.Load(true, new LfCardCycle([Extra(2)]));
        Assert.True(editor.SupportsMultiLf);
        Assert.False(editor.ShowLfCycle);
        Assert.True(editor.CyclePerField);
    }

    [Fact]
    public void OldFirmwareUsesUnifiedListWithSingleLfCardAndClear()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var first = Card(1);
        var second = Card(2, TagSpecificType.Viking);
        library.Add(first); library.Add(second);
        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x }, () => { }, _ => { });
        editor.SetLfCapabilities([]);
        editor.Lf.UidRead(TagSpecificType.Em410x, first.Uid);
        Assert.False(editor.SupportsMultiLf);
        Assert.False(editor.HasPendingChanges);
        Assert.Single(editor.LfCards.Cards);
        Assert.Same(editor.LfCards.Cards[0], editor.LfCards.SelectedCard);
        Assert.False(editor.LfCards.CanAdd);
        // Deleting clears the card so a different card can be added.
        editor.LfCards.SelectedCard!.RemoveCommand.Execute(null);
        Assert.False(editor.Lf.HasCard);
        Assert.Empty(editor.LfCards.Cards);
        Assert.Null(editor.LfCards.SelectedCard);
        Assert.True(editor.LfCards.CanAdd);
        Assert.True(editor.HasPendingChanges);

        editor.LfCards.AddCommand.Execute(null);
        Assert.True(editor.IsPicking);
        Assert.Equal("Choose a saved LF card", editor.PickerTitle);
        Assert.Equal(2, editor.PickerCards.Count);
        editor.PickSavedCard(editor.Lf, second);
        Assert.Equal(TagSpecificType.Viking, editor.Lf.Type);
        Assert.Equal(second.Uid, editor.Lf.CurrentCard().Uid);
        Assert.Same(editor.LfCards.Cards[0], editor.LfCards.SelectedCard);
    }

    [Fact]
    public void MultiLfRequiresBothCycleCommands()
    {
        var editor = new SlotEditorViewModel(new DeviceService([]), new CardLibrary(new MemoryKeyValueStore()),
            new SlotInfo { Index = 1 }, () => { }, _ => { });
        Assert.False(editor.SupportsMultiLf);
        editor.SetLfCapabilities([(ushort)Command.LfSetCycle]);
        Assert.False(editor.SupportsMultiLf);
        editor.SetLfCapabilities([(ushort)Command.LfGetCycle]);
        Assert.False(editor.SupportsMultiLf);
        editor.SetLfCapabilities([(ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle]);
        Assert.True(editor.SupportsMultiLf);
        editor.SetLfCapabilities([]);
        Assert.False(editor.SupportsMultiLf);
    }

    [Fact]
    public void MixesEm410xAndElectraCardsInOneCycle()
    {
        var (list, side, _) = Create(held: true);
        list.Add(ElectraCard(2));
        list.Add(Card(3));
        Assert.Equal(3, list.Cards.Count);
        Assert.Equal([TagSpecificType.Em410xElectra, TagSpecificType.Em410x],
            list.Cycle().Extras.Select(c => c.Type));
        Assert.Equal(ElectraCard(2).Uid, list.Cycle().Extras[0].Id);
        // An Electra card moved first becomes the slot's own card, with the EM410x cards after it.
        list.Move(list.Cards[1], -1);
        Assert.Equal(TagSpecificType.Em410xElectra, side.Type);
        Assert.Equal(ElectraCard(2).Uid, side.CurrentCard().Uid);
        Assert.True(list.CanAdd);
        Assert.Equal([TagSpecificType.Em410x, TagSpecificType.Em410x], list.Cycle().Extras.Select(c => c.Type));
    }

    [Fact]
    public void LoadedElectraCardsKeepTheirTypeAndRefuseMalformedOnes()
    {
        var (list, _, _) = Create(held: true);
        var electra = new LfCycleCard(TagSpecificType.Em410xElectra, ElectraCard(2).Uid);
        list.Load(true, new LfCardCycle([electra]));
        var loadedElectra = (LfSlotCardViewModel)list.Cards[1];
        Assert.Equal(TagSpecificType.Em410xElectra, loadedElectra.Card.Tag);
        Assert.Equal(TagSpecificType.Em410xElectra.DisplayName() + " " + Convert.ToHexString(electra.Id), loadedElectra.Card.Name);
        Assert.False(list.IsDirty);
        Assert.False(list.CanChoose(new CardSave { Tag = TagSpecificType.Em410xElectra, Uid = new byte[5] }));
        Assert.True(list.CanChoose(ElectraCard(3)));
    }

    [Fact]
    public void AllowsSlotFrequencyEditsAndCustomKHzAndSelectionWithoutOpeningEditor()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var opened = 0;
        var info = new SlotInfo { Index = 1 };
        var side = new SlotSideViewModel(TagSenseType.Lf, info, library, true, () => { }, _ => { },
            _ => System.Threading.Tasks.Task.CompletedTask, _ => opened++);
        var list = new LfSlotListViewModel(side, library, () => { }, _ => opened++);
        list.Load(true, new LfCardCycle([]), supportsFrequency: true);

        list.Add(Card(1));
        Assert.True(list.CanChoose(Card(1)));
        Assert.Same(list.Cards[0], list.SelectedCard);
        Assert.Equal(string.Empty, list.Cards[0].FrequencyPrefix);
        Assert.Equal(string.Empty, list.Cards[0].FrequencyPrefixSeparator);

        // Changing card 0 to 134.83 kHz puts frequency first in the second line and lets Card(1) be added again.
        list.SelectedCard!.SelectedFrequencyOption = LfFrequencies.FindPreset(134_830)!;
        Assert.Equal(LfFrequencies.FormatKHz(134_830), list.Cards[0].FrequencyPrefix);
        Assert.Equal(" · ", list.Cards[0].FrequencyPrefixSeparator);
        Assert.StartsWith("EM410X", list.Cards[0].Subtitle);
        Assert.True(list.CanChoose(Card(1)));
        list.Add(Card(1));
        Assert.Equal(2, list.Cards.Count);
        Assert.Same(list.Cards[1], list.SelectedCard);

        // Clicking a card selects it without opening the card editor; double-click opens it.
        list.OpenItem(list.Cards[0]);
        Assert.Same(list.Cards[0], list.SelectedCard);
        Assert.Equal(0, opened);
        list.DoubleClickItem(list.Cards[0]);
        Assert.Equal(1, opened);
        opened = 0;

        var cycle = list.Cycle();
        Assert.Equal(134_830, cycle.EffectivePrimaryFrequencyHz);
        Assert.Equal(125_000, cycle.Extras.Single().EffectiveFrequencyHz);

        // Selecting Custom exposes numeric kHz editing and tracks dirty state.
        list.MarkSaved();
        Assert.False(list.IsDirty);
        var second = list.Cards[1];
        list.OpenItem(second);
        second.SelectedFrequencyOption = second.FrequencyOptions[^1];
        Assert.True(second.IsCustomFrequency);
        second.FrequencyKHz = 131.5m;
        Assert.True(list.IsDirty);
        Assert.Equal(131_500, list.Cycle().Extras.Single().EffectiveFrequencyHz);
    }

    [Fact]
    public void HfSlotListSelectsSingleCardAndClearsCleanly()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var hfCard = new CardSave
        {
            Name = "Badge HF",
            Tag = TagSpecificType.Mifare1024,
            Uid = [0x01, 0x02, 0x03, 0x04],
            Sak = 0x08,
            Atqa = [0x04, 0x00],
        };
        library.Add(hfCard);
        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1 }, () => { }, _ => { });

        Assert.False(editor.HfCards.HasCards);
        Assert.True(editor.HfCards.CanAdd);
        Assert.Null(editor.HfCards.SelectedCard);

        editor.PickSavedCard(editor.Hf, hfCard);
        Assert.True(editor.HfCards.HasCards);
        Assert.False(editor.HfCards.CanAdd);
        Assert.Same(editor.HfCards.Cards[0], editor.HfCards.SelectedCard);
        Assert.Equal("Badge HF", editor.HfCards.SelectedCard!.Title);

        editor.HfCards.SelectedCard.RemoveCommand.Execute(null);
        Assert.False(editor.HfCards.HasCards);
        Assert.True(editor.HfCards.CanAdd);
        Assert.Null(editor.HfCards.SelectedCard);
    }

    [Fact]
    public void KeepsMatchedDuplicateNameStableAcrossFrequencyUpdates()
    {
        var library = new CardLibrary(new MemoryKeyValueStore());
        var copy = new CardSave { Name = "Frunzya (2)", Tag = TagSpecificType.Em410x, Uid = Card(1).Uid };
        var primary = new CardSave { Name = "Frunzya", Tag = TagSpecificType.Em410x, Uid = Card(1).Uid };
        library.Add(copy);
        library.Add(primary);

        var editor = new SlotEditorViewModel(new DeviceService([]), library,
            new SlotInfo { Index = 1, LfType = TagSpecificType.Em410x, LfNick = "Frunzya" }, () => { }, _ => { });
        editor.SetLfCapabilities([
            (ushort)Command.LfSetCycle, (ushort)Command.LfGetCycle,
            (ushort)Command.LfSetFrequency, (ushort)Command.LfGetFrequency,
        ]);
        editor.Lf.UidRead(TagSpecificType.Em410x, primary.Uid);
        editor.LfCards.Load(true, new LfCardCycle([]), supportsFrequency: true);

        var row = editor.LfCards.Cards[0];
        Assert.Equal("Frunzya", row.Title);

        row.SelectedFrequencyOption = LfFrequencies.FindPreset(134_830)!;
        editor.Lf.SetSavedLfFrequency(134_830);
        editor.LfCards.RefreshPrimary();

        Assert.Same(row, editor.LfCards.Cards[0]);
        Assert.Equal("Frunzya", editor.LfCards.Cards[0].Title);
    }

    [Fact]
    public void CurrentCycleCardMarksActiveCardOnlyWhenMultipleCardsExistWithoutChangingSelection()
    {
        var (list, _, _) = Create(held: true);
        list.SetCurrentCycleIndex(0);
        Assert.False(list.Cards[0].IsCurrentCycleCard);

        list.Load(true, new LfCardCycle([Extra(2), Extra(3)]), currentIndex: 1);
        Assert.Equal(3, list.Cards.Count);
        Assert.Same(list.Cards[0], list.SelectedCard);
        Assert.False(list.Cards[0].IsCurrentCycleCard);
        Assert.True(list.Cards[1].IsCurrentCycleCard);
        Assert.False(list.Cards[2].IsCurrentCycleCard);

        list.SelectedCard = list.Cards[1];
        list.SetCurrentCycleIndex(2);
        Assert.Same(list.Cards[1], list.SelectedCard);
        Assert.False(list.Cards[0].IsCurrentCycleCard);
        Assert.False(list.Cards[1].IsCurrentCycleCard);
        Assert.True(list.Cards[2].IsCurrentCycleCard);

        list.Add(Card(4));
        Assert.All(list.Cards, card => Assert.False(card.IsCurrentCycleCard));
        Assert.Same(list.Cards[3], list.SelectedCard);
    }
}
