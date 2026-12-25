using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Input;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.ViewModels;

public sealed partial class CardsViewModel
{
    private sealed record SlotLoad(ChameleonClient Client, CardSave Card, int Slot, int Count, bool CanAppend,
        HfCardList? Hf, LfCardList? Lf, LfCardCycle? LegacyCycle);

    private SlotLoad? _pendingSlotLoad;

    public ICommand ReplaceSlotCardsCommand { get; }
    public ICommand AppendSlotCardCommand { get; }
    public bool IsSlotLoadOpen => _action == CardAction.SlotLoad;
    public bool CanAppendSlotCard => _pendingSlotLoad?.CanAppend == true;
    public string SlotLoadText => _pendingSlotLoad is { } load
        ? string.Format(Strings.Cards_SlotContainsCards, load.Slot, Loc.Plural(Strings.Plural_Cards, load.Count),
            load.Card.Sense == TagSenseType.Hf ? "HF" : "LF")
        : string.Empty;

    private Task LoadToSlotAsync(SlotTargetViewModel target) => RunAsync(async () =>
    {
        if (_device.Client is not { } client || ActionCard() is not { } card) return;
        var form = Form;
        SlotLoad load;
        try
        {
            if (card.Sense == TagSenseType.Undefined)
                throw new NotSupportedException(Strings.Device_PickTagType);
            if (card.IsDesfireSnapshot)
                throw new NotSupportedException(Strings.Cards_DesfireCannotLoadToSlot);
            load = await client.WithSlotLockAsync(() => ReadSlotLoadAsync(client, card, target.Index));
        }
        catch
        {
            if (IsSlotsOpen) Action = CardAction.None;
            throw;
        }
        if (!IsSlotsOpen || !ReferenceEquals(form, Form) || !ReferenceEquals(client, _device.Client)) return;

        if (load.Count > 0)
        {
            _pendingSlotLoad = load;
            Action = CardAction.SlotLoad;
            return;
        }
        Action = CardAction.None;
        await WriteSlotLoadAsync(load, append: false);
    });

    private static async Task<SlotLoad> ReadSlotLoadAsync(ChameleonClient client, CardSave card, int slot)
    {
        var hf = card.Sense == TagSenseType.Hf;
        var infos = await client.GetAllSlotsAsync();
        var info = infos.Single(s => s.Index == slot);
        var id = Guid.TryParse(card.Id, out var guid) && guid != Guid.Empty ? guid : (Guid?)null;
        if (hf && await client.GetHfProfilesAsync(slot) is { } hfList)
        {
            var canAppend = hfList.Cards.Length < ushort.MaxValue &&
                (id is null || !hfList.Cards.Any(c => c.Meta?.CardId == id));
            if (!hfList.IsStored && hfList.Cards.Length == 1 && !string.IsNullOrEmpty(info.HfNick))
                hfList = hfList with { Cards = [hfList.Cards[0] with { Meta = new ProfileMetadata(null, info.HfNick) }] };
            return new(client, card, slot, hfList.Cards.Length, canAppend, hfList, null, null);
        }
        if (hf)
            return new(client, card, slot, info.HfType == TagSpecificType.Undefined ? 0 : 1, false, null, null, null);

        var native = await client.SupportsManualLfProfilesAsync();
        if (native && await client.GetLfProfilesAsync(slot) is { } lfList)
        {
            var canAppend = lfList.Cards.Length < ushort.MaxValue &&
                (id is null || !(lfList.Metadata?.Any(m => m.CardId == id) ?? false));
            return new(client, card, slot, lfList.Cards.Length, canAppend, null, lfList with { Switch = null }, null);
        }

        if (info.LfType != TagSpecificType.Undefined) await client.ReadLfCyclesAsync([info]);
        var cycle = info.LfCycle;
        var count = info.LfType == TagSpecificType.Undefined ? 0 : 1 + (cycle?.Extras.Length ?? 0);
        if (native)
        {
            if (count == 0) return new(client, card, slot, 0, true, null, new LfCardList([]), null);
            var primaryId = await client.GetLfEmulatorIdAsync(slot, info.LfType);
            var primary = new LfCycleCard(info.LfType, primaryId, info.LfFrequencyHz);
            var settings = cycle is null ? null : new CardSwitchSettings((CardSwitchMode)cycle.Mode, cycle.Bursts, cycle.GapSteps);
            var meta = string.IsNullOrEmpty(info.LfNick) ? null : new[] { new ProfileMetadata(null, info.LfNick) };
            var list = new LfCardList([primary, .. cycle?.Extras ?? []], Switch: settings, Metadata: meta);
            return new(client, card, slot, count, true, null, list, null);
        }

        var caps = await client.GetCapabilitiesAsync();
        var canAppendLegacy = cycle is not null && count < LfCardCycle.MaxCards &&
            (caps.Contains((ushort)Command.LfSetSlotCycle) || caps.Contains((ushort)Command.LfSetCycle));
        return new(client, card, slot, count, canAppendLegacy, null, null, cycle);
    }

    private Task ConfirmSlotLoadAsync(bool append) => RunAsync(async () =>
    {
        if (_pendingSlotLoad is not { } load || !ReferenceEquals(load.Client, _device.Client) ||
            (append && !load.CanAppend)) return;
        Action = CardAction.None;
        await WriteSlotLoadAsync(load, append);
    });

    private async Task WriteSlotLoadAsync(SlotLoad load, bool append)
    {
        var (client, card, slot) = (load.Client, load.Card, load.Slot);
        var progress = new Progress<MifareProgress>(p =>
            ProgressText = string.Format(Strings.Common_UploadingProgress, p.Done, p.Total));
        try
        {
            await client.WithSlotLockAsync(async () =>
            {
                // Legacy records have no list revision. Re-read them under the write lock so an
                // append cannot overwrite changes made while the confirmation was open.
                if (load.Hf is { IsStored: false } || (load.Hf is null && (load.Lf?.Revision ?? 0) == 0))
                {
                    var current = await ReadSlotLoadAsync(client, card, slot);
                    if (current.Count != load.Count || (append && !current.CanAppend))
                        throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                    load = current;
                }
                if (load.Hf is { } hf)
                {
                    var entry = new StoredHfCard(0, HfCompactCodec.FromCardSave(card), ProfileMetadata.FromCard(card));
                    var list = hf with { Cards = append ? [.. hf.Cards, entry] : [entry],
                        SelectedIndex = append ? hf.Cards.Length : 0, Switch = null };
                    await client.SetHfProfilesAsync(slot, append ? list : StoredCardLists.ReuseHfRecords(list, hf));
                }
                else if (load.Lf is { } lf)
                {
                    var entry = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid);
                    var meta = ProfileMetadata.FromCard(card);
                    var existingMeta = Enumerable.Range(0, lf.Cards.Length)
                        .Select(i => lf.Metadata is { } ms && i < ms.Length ? ms[i] : ProfileMetadata.Empty);
                    await client.SetLfProfilesAsync(slot, lf with
                    {
                        Cards = append ? [.. lf.Cards, entry] : [entry],
                        Metadata = append ? [.. existingMeta, meta] : [meta],
                        SelectedIndex = append ? lf.Cards.Length : 0,
                        // Only legacy migration needs to set switching settings after the list commit.
                        Switch = append ? lf.Switch : null,
                    });
                }
                else if (append && load.LegacyCycle is { } cycle)
                {
                    var entry = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid);
                    await client.SetLfCycleAsync(slot, cycle with { Extras = [.. cycle.Extras, entry] });
                }
                else
                {
                    await client.LoadCardToSlotAsync(card, slot, progress, activateSlot: true);
                    if (load.LegacyCycle is { Extras.Length: > 0 })
                    {
                        await client.SetLfCycleAsync(slot, new LfCardCycle([]));
                        await client.SaveSlotConfigAsync();
                    }
                    return;
                }

                await client.SetDeviceModeAsync(DeviceMode.Tag);
                await client.SetSlotEnableAsync(slot, card.Sense, true);
                await client.SetActiveSlotAsync(slot);
                if (load.Hf is not null || load.Lf is not null)
                {
                    await client.SetSlotNickAsync(slot, card.Sense, ChameleonClient.SlotNickFor(card));
                    if (!append)
                    {
                        try { await client.SetSlotColorModeAsync(slot, card.Sense, DeviceSlotColorMode.Card, card.Color); }
                        catch (ChameleonException) { }
                    }
                    else if (!await client.SupportsSlotColorModesAsync())
                    {
                        try { await client.SetSlotColorAsync(slot, card.Sense, card.Color); }
                        catch (ChameleonException) { }
                    }
                }
                await client.SaveSlotConfigAsync();
            });
        }
        finally
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() => ProgressText = null);
        }

        var slots = await ReadSlotsWithSummariesAsync(client);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { _slotInfos = slots; RebuildTargets(); });
        Notify(string.Format(append ? Strings.Cards_SlotCardAdded : Strings.Cards_NowEmulated, card.Name, slot));
    }

    // Saving edits to a card loaded from the library must update its profile in place.
    // A legacy type reset would fail on a managed list and could affect other cards.
    private static Task<bool> UpdateLoadedProfileAsync(ChameleonClient client, CardSave card, int slot) =>
        client.WithSlotLockAsync(async () =>
        {
            var meta = ProfileMetadata.FromCard(card);
            bool selected;
            if (card.Sense == TagSenseType.Hf && await client.GetHfProfilesAsync(slot) is { IsStored: true } hf)
            {
                var index = Array.FindIndex(hf.Cards, c => c.Meta?.CardId == meta.CardId);
                if (index < 0) throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                var record = HfCompactCodec.FromCardSave(card);
                var old = hf.Cards[index];
                var key = HfCompactCodec.Encode(old.Card).AsSpan().SequenceEqual(HfCompactCodec.Encode(record)) ? old.Key : (ushort)0;
                hf.Cards[index] = new StoredHfCard(key, record, meta);
                await client.SetHfProfilesAsync(slot, hf with { Switch = null });
                selected = index == hf.SelectedIndex;
            }
            else if (card.Sense == TagSenseType.Lf && await client.GetLfProfilesAsync(slot) is { } lf)
            {
                var metadata = Enumerable.Range(0, lf.Cards.Length)
                    .Select(i => lf.Metadata is { } ms && i < ms.Length ? ms[i] : ProfileMetadata.Empty).ToArray();
                var index = Array.FindIndex(metadata, m => m.CardId == meta.CardId);
                if (index < 0) throw new ChameleonException(Strings.Profiles_Changed, Status.StateConflict);
                lf.Cards[index] = new LfCycleCard(ChameleonClient.SlotTypeFor(card.Tag), card.Uid, lf.Cards[index].FrequencyHz);
                metadata[index] = meta;
                await client.SetLfProfilesAsync(slot, lf with { Switch = null, Metadata = metadata });
                selected = index == lf.SelectedIndex;
            }
            else return false;

            if (selected)
            {
                await client.SetSlotNickAsync(slot, card.Sense, ChameleonClient.SlotNickFor(card));
                if (!await client.SupportsSlotColorModesAsync())
                {
                    try { await client.SetSlotColorAsync(slot, card.Sense, card.Color); }
                    catch (ChameleonException) { }
                }
            }
            await client.SaveSlotConfigAsync();
            return true;
        });
}
