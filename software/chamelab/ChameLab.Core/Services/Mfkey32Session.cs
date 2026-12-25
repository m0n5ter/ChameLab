using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

/// <summary>Summary of captured reader authentications for one classic block and key type.</summary>
public sealed record Mfkey32NonceGroup(int Sector, int Block, MfKeyType KeyType, int DistinctCount, int TotalCount)
{
    /// <summary>True when at least two distinct exchanges exist for mfkey32 recovery.</summary>
    public bool IsReady => DistinctCount >= 2;
}

/// <summary>Location of an existing matching card on the device (slot and optional HF profile index).</summary>
public readonly record struct Mfkey32SlotMatch(int SlotIndex, int? ProfileIndex);

/// <summary>
/// Manages device emulation state and incremental mfkey32 detection log collection for a single card session.
/// </summary>
public sealed class Mfkey32Session
{
    private readonly List<DetectionLog> _capturedLogs = [];
    private readonly HashSet<(int Block, MfKeyType KeyType, string UidHex, string NtHex, string NrHex, string ArHex)> _seen = [];

    private DeviceMode _previousMode;
    private int _previousSlot;
    private Mf1EmulatorConfig? _originalConfig;
    private CardSwitchSettings? _originalSwitchSettings;
    private bool _slotChanged;
    private bool _modeChanged;
    private bool _emulationModified;
    private bool _keepCardInSlot = true;
    private bool _addedCardRemoved;
    private ushort? _addedProfileKey;
    private int _previousSelectedIndex;
    private bool? _previousHfEnabled;
    private string? _previousHfNick;
    private string? _previousHfColor;
    private bool _slotWasEmptyBeforeLegacyUpload;
    private int _lastRawLogCount = -1;

    public Mfkey32Session(ChameleonClient client, CardSave card)
    {
        Client = client;
        Card = card;
    }

    public ChameleonClient Client { get; }
    public CardSave Card { get; }
    public int SelectedSlot { get; private set; }
    public bool SlotUploaded { get; private set; }
    public bool CardAdded { get; private set; }
    public bool HasPendingAddedCardCleanup => CardAdded && !_keepCardInSlot && !_addedCardRemoved;
    public IReadOnlyList<DetectionLog> CapturedLogs => _capturedLogs;
    public bool NeedsRestore => _slotChanged || _modeChanged || _emulationModified || _originalSwitchSettings is not null;

    /// <summary>
    /// Searches all slots (including stored HF profile lists) for <paramref name="card"/>,
    /// preferring the active slot and then the lowest slot index.
    /// </summary>
    public static async Task<Mfkey32SlotMatch?> FindCardInSlotsAsync(
        ChameleonClient client,
        IReadOnlyList<SlotInfo> slots,
        CardSave card,
        CancellationToken ct = default)
    {
        var targetType = ChameleonClient.SlotTypeFor(card.Tag);
        var cardGuid = TryParseCardGuid(card);

        foreach (var slot in slots.OrderByDescending(s => s.IsActive).ThenBy(s => s.Index))
        {
            if (slot.HfProfileCount > 0)
            {
                var idx = FindMatchingHeaderIndex(slot.HfProfileHeaders, slot.HfProfileSelectedIndex, targetType, card, cardGuid);
                if (idx >= 0)
                    return new Mfkey32SlotMatch(slot.Index, idx);

                if (slot.HfProfileCount > slot.HfProfileHeaders.Length
                    && await client.GetHfProfilesAsync(slot.Index, ct) is { } full)
                {
                    var fullIdx = FindMatchingProfileIndex(full.Cards, full.SelectedIndex, targetType, card, cardGuid);
                    if (fullIdx >= 0)
                        return new Mfkey32SlotMatch(slot.Index, fullIdx);
                }
            }
            else if (ChameleonClient.SlotHoldsCard(slot, card))
            {
                return new Mfkey32SlotMatch(slot.Index, null);
            }
        }

        return null;
    }

    /// <summary>
    /// Ensures <paramref name="slot1Based"/> holds <see cref="Card"/> (activating an existing profile
    /// or appending it to the slot's HF profile list) and starts tag emulation with detection enabled.
    /// </summary>
    public async Task PrepareSlotAsync(
        int slot1Based,
        IReadOnlyList<SlotInfo> slots,
        IProgress<MifareProgress>? uploadProgress = null,
        CancellationToken ct = default,
        int? existingProfileIndex = null,
        bool keepCardInSlot = true)
    {
        SelectedSlot = slot1Based;
        SlotUploaded = false;
        CardAdded = false;
        _keepCardInSlot = keepCardInSlot;
        _addedCardRemoved = false;
        _addedProfileKey = null;
        _previousSelectedIndex = 0;
        _previousHfEnabled = null;
        _previousHfNick = null;
        _previousHfColor = null;
        _slotWasEmptyBeforeLegacyUpload = false;
        _originalSwitchSettings = null;

        // Capture mode and active slot before any state mutation so cancellation can restore cleanly.
        _previousMode = await Client.GetDeviceModeAsync(ct);
        _previousSlot = await Client.GetActiveSlotAsync(ct);

        var existingSlot = slots.FirstOrDefault(s => s.Index == slot1Based);

        if (await Client.SupportsManualHfProfilesAsync(ct)
            && await Client.GetHfProfilesAsync(slot1Based, ct) is { } hfList)
        {
            await PrepareProfileSlotAsync(slot1Based, existingSlot, hfList, existingProfileIndex, uploadProgress, ct);
        }
        else
        {
            await PrepareLegacySlotAsync(slot1Based, existingSlot, uploadProgress, ct);
        }

        await EnterDetectionEmulationAsync(ct);
    }

    private async Task PrepareProfileSlotAsync(
        int slot1Based,
        SlotInfo? existingSlot,
        HfCardList hfList,
        int? existingProfileIndex,
        IProgress<MifareProgress>? uploadProgress,
        CancellationToken ct)
    {
        var targetType = ChameleonClient.SlotTypeFor(Card.Tag);
        var cardGuid = TryParseCardGuid(Card);

        var matchedIndex = existingProfileIndex is >= 0 and var hint && hint < hfList.Cards.Length
            && ProfileMatches(hfList.Cards[hint], targetType, Card, cardGuid)
                ? hint
                : FindMatchingProfileIndex(hfList.Cards, hfList.SelectedIndex, targetType, Card, cardGuid);

        if (matchedIndex >= 0)
        {
            if (hfList.SelectedIndex != matchedIndex)
                await Client.SelectHfProfileAsync(slot1Based, hfList.Revision, matchedIndex, ct);

            if (existingSlot is { HfEnabled: false })
            {
                _previousHfEnabled = false;
                await Client.SetSlotEnableAsync(slot1Based, TagSenseType.Hf, true, ct);
            }

            _slotChanged = _previousSlot != slot1Based;
            await Client.SetActiveSlotAsync(slot1Based, ct);
            return;
        }

        // Preserve a legacy single card's nick when migrating the slot to a stored profile list.
        if (!hfList.IsStored && hfList.Cards.Length == 1 && !string.IsNullOrEmpty(existingSlot?.HfNick))
        {
            hfList = hfList with
            {
                Cards = [hfList.Cards[0] with { Meta = new ProfileMetadata(null, existingSlot.HfNick) }],
            };
        }

        _previousSelectedIndex = hfList.Cards.Length > 0 ? hfList.SelectedIndex : 0;
        _previousHfEnabled = existingSlot?.HfEnabled ?? false;
        _previousHfNick = existingSlot?.HfNick;
        _previousHfColor = existingSlot?.HfColor;

        var entry = new StoredHfCard(0, HfCompactCodec.FromCardSave(Card), ProfileMetadata.FromCard(Card));
        var updated = hfList with
        {
            Cards = [.. hfList.Cards, entry],
            SelectedIndex = hfList.Cards.Length,
            Switch = null,
        };
        var (_, keys) = await Client.SetHfProfilesWithResultAsync(slot1Based, updated, ct: ct);
        _addedProfileKey = keys[^1];
        CardAdded = true;
        SlotUploaded = true;

        var totalBlocks = Math.Min(Card.Data.Count, targetType.MifareClassicBlocks());
        if (totalBlocks > 0)
            uploadProgress?.Report(new MifareProgress(totalBlocks, totalBlocks, totalBlocks));

        await Client.SetSlotEnableAsync(slot1Based, TagSenseType.Hf, true, ct);
        await Client.SetSlotNickAsync(slot1Based, TagSenseType.Hf, ChameleonClient.SlotNickFor(Card), ct);
        try { await Client.SetSlotColorAsync(slot1Based, TagSenseType.Hf, Card.Color, ct); }
        catch (ChameleonException) { /* older firmware: no per-card LED colors */ }
        await Client.SaveSlotConfigAsync(ct);

        _slotChanged = true;
        _modeChanged = true;
        await Client.SetActiveSlotAsync(slot1Based, ct);
    }

    private async Task PrepareLegacySlotAsync(
        int slot1Based,
        SlotInfo? existingSlot,
        IProgress<MifareProgress>? uploadProgress,
        CancellationToken ct)
    {
        var needsUpload = existingSlot is null || !ChameleonClient.SlotHoldsCard(existingSlot, Card);

        _slotChanged = _previousSlot != slot1Based;
        await Client.SetActiveSlotAsync(slot1Based, ct);

        if (!needsUpload)
        {
            try
            {
                var identity = await Client.GetHf14aEmulatorIdentityAsync(ct);
                if (identity.Uid.Length > 0
                    && (!identity.Uid.AsSpan().SequenceEqual(Card.Uid) || identity.Sak != Card.Sak))
                    needsUpload = true;
            }
            catch (ChameleonException)
            {
                // Ignore unsupported/empty anti-collision query when SlotHoldsCard already matched.
            }
        }

        if (needsUpload)
        {
            _slotWasEmptyBeforeLegacyUpload = existingSlot is null || existingSlot.HfType == TagSpecificType.Undefined;
            _slotChanged = true;
            _modeChanged = true;
            await Client.LoadCardToSlotAsync(Card, slot1Based, uploadProgress, ct);
            CardAdded = true;
            SlotUploaded = true;
            await Client.SetActiveSlotAsync(slot1Based, ct);
        }
    }

    /// <summary>Re-enters detection emulation on <see cref="SelectedSlot"/> when collecting additional nonces.</summary>
    public async Task ResumeEmulationAsync(CancellationToken ct = default)
    {
        if (SelectedSlot <= 0)
            throw new InvalidOperationException("Slot has not been prepared.");

        _previousMode = await Client.GetDeviceModeAsync(ct);
        _previousSlot = await Client.GetActiveSlotAsync(ct);

        _slotChanged = _previousSlot != SelectedSlot;
        await Client.SetActiveSlotAsync(SelectedSlot, ct);

        await EnterDetectionEmulationAsync(ct);
    }

    private async Task EnterDetectionEmulationAsync(CancellationToken ct)
    {
        if (await Client.SupportsProfileModeAsync(true, ct))
        {
            var modeInfo = await Client.GetHfProfileModeAsync(SelectedSlot, ct);
            if (modeInfo is { Settings.Mode: not CardSwitchMode.Manual } info)
            {
                _originalSwitchSettings ??= info.Settings;
                await Client.SetHfProfileModeAsync(
                    SelectedSlot,
                    info.Revision,
                    info.Settings with { Mode = CardSwitchMode.Manual },
                    ct);
            }
        }

        _originalConfig = await Client.GetMf1EmulatorConfigAsync(ct);

        _modeChanged = true;
        await Client.SetDeviceModeAsync(DeviceMode.Tag, ct);

        // Record intent before sending: cancellation can arrive after the device applied a command.
        _emulationModified = true;
        await Client.SetMf1WriteModeAsync(EmulatorWriteMode.Denied, ct);
        await Client.SetMf1DetectionEnableAsync(false, ct);
        await Client.SetMf1DetectionEnableAsync(true, ct);
        _lastRawLogCount = 0;
    }

    /// <summary>
    /// Polls device detection logs and merges matching classic authentications into <see cref="CapturedLogs"/>.
    /// Returns true if new distinct exchanges were added.
    /// </summary>
    public async Task<bool> PollLogsAsync(CancellationToken ct = default)
    {
        var count = await Client.GetMf1DetectionCountAsync(ct);
        if (count == 0 && _lastRawLogCount == 0)
            return false;
        if (count == _lastRawLogCount)
            return false;

        var logs = await Client.GetAllMf1DetectionLogsAsync(ct);
        _lastRawLogCount = count;

        var maxBlock = Card.Tag.MifareClassicBlocks();
        var uidTail = Card.Uid.Length >= 4 ? Card.Uid.AsSpan(Card.Uid.Length - 4) : Card.Uid.AsSpan();
        var added = false;

        foreach (var log in logs)
        {
            if (log.IsNested || log.Block >= maxBlock || !log.Uid.AsSpan().SequenceEqual(uidTail))
                continue;

            var key = (log.Block, log.KeyType, log.UidHex, log.NtHex, log.NrHex, log.ArHex);
            if (_seen.Add(key))
            {
                _capturedLogs.Add(log);
                added = true;
            }
        }

        return added;
    }

    /// <summary>
    /// Restores emulator write/detection settings, HF profile switch mode, active slot, and device mode.
    /// Optionally removes the temporary card if it was added and <c>keepCardInSlot</c> was false.
    /// Idempotent across multiple calls.
    /// </summary>
    public async Task<bool> RestoreAsync(bool removeAddedCard = false)
    {
        var origConfig = _originalConfig;
        var origSwitch = _originalSwitchSettings;
        var restoreEmulation = _emulationModified && origConfig is not null;
        var restoreSlot = _slotChanged;
        var restoreMode = _modeChanged;
        var shouldCleanup = removeAddedCard && HasPendingAddedCardCleanup;
        var restoreEnabled = !CardAdded && _previousHfEnabled == false;

        if (!restoreEmulation && !restoreSlot && !restoreMode && origSwitch is null && !shouldCleanup && !restoreEnabled)
            return true;

        _emulationModified = false;
        _slotChanged = false;
        _modeChanged = false;
        _originalSwitchSettings = null;
        if (restoreEnabled) _previousHfEnabled = null;

        try
        {
            await Client.WithSlotLockAsync(async () =>
            {
                if (restoreEmulation && origConfig is not null)
                {
                    await Client.SetActiveSlotAsync(SelectedSlot);
                    await Client.SetMf1WriteModeAsync(origConfig.WriteMode);
                    await Client.SetMf1DetectionEnableAsync(origConfig.Detection);
                }

                if (origSwitch is not null)
                {
                    var currentMode = await Client.GetHfProfileModeAsync(SelectedSlot);
                    if (currentMode is { } m)
                        await Client.SetHfProfileModeAsync(SelectedSlot, m.Revision, origSwitch);
                }

                if (restoreEnabled)
                    await Client.SetSlotEnableAsync(SelectedSlot, TagSenseType.Hf, false);

                if (shouldCleanup)
                    await CleanupAddedCardCoreAsync();

                if (restoreSlot)
                    await Client.SetActiveSlotAsync(_previousSlot);

                if (restoreMode)
                    await Client.SetDeviceModeAsync(_previousMode);
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Removes the temporarily appended card from <see cref="SelectedSlot"/> when it was added
    /// during this session and <c>keepCardInSlot</c> is false. Idempotent.
    /// </summary>
    public async Task<bool> CleanupAddedCardAsync()
    {
        if (!HasPendingAddedCardCleanup)
            return true;

        try
        {
            await Client.WithSlotLockAsync(CleanupAddedCardCoreAsync);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task CleanupAddedCardCoreAsync()
    {
        if (!HasPendingAddedCardCleanup)
            return;

        _addedCardRemoved = true;

        if (_addedProfileKey is { } addedKey)
        {
            var current = await Client.GetHfProfilesAsync(SelectedSlot);
            if (current is null)
                return;

            var remaining = current.Cards.Where(c => c.Key != addedKey).ToArray();
            if (remaining.Length == current.Cards.Length)
                return;

            if (remaining.Length == 0)
            {
                await Client.DeleteSlotSenseTypeAsync(SelectedSlot, TagSenseType.Hf);
                try { await Client.DeleteSlotNickAsync(SelectedSlot, TagSenseType.Hf); }
                catch (ChameleonException) { }
                await Client.SaveSlotConfigAsync();
                return;
            }

            var restoredSelected = Math.Clamp(_previousSelectedIndex, 0, remaining.Length - 1);
            await Client.SetHfProfilesAsync(SelectedSlot, current with
            {
                Cards = remaining,
                SelectedIndex = restoredSelected,
                Switch = null,
            });

            if (string.IsNullOrEmpty(_previousHfNick))
            {
                try { await Client.DeleteSlotNickAsync(SelectedSlot, TagSenseType.Hf); }
                catch (ChameleonException) { }
            }
            else
            {
                await Client.SetSlotNickAsync(SelectedSlot, TagSenseType.Hf, _previousHfNick);
            }

            try { await Client.SetSlotColorAsync(SelectedSlot, TagSenseType.Hf, _previousHfColor); }
            catch (ChameleonException) { }

            if (_previousHfEnabled == false)
                await Client.SetSlotEnableAsync(SelectedSlot, TagSenseType.Hf, false);

            await Client.SaveSlotConfigAsync();
            return;
        }

        if (_slotWasEmptyBeforeLegacyUpload)
        {
            await Client.DeleteSlotSenseTypeAsync(SelectedSlot, TagSenseType.Hf);
            try { await Client.DeleteSlotNickAsync(SelectedSlot, TagSenseType.Hf); }
            catch (ChameleonException) { }
            await Client.SaveSlotConfigAsync();
        }
    }

    private static Guid? TryParseCardGuid(CardSave card) =>
        Guid.TryParse(card.Id, out var guid) && guid != Guid.Empty ? guid : null;

    private static int FindMatchingHeaderIndex(
        IReadOnlyList<HfProfileHeader> headers,
        int selectedIndex,
        TagSpecificType targetType,
        CardSave card,
        Guid? cardGuid)
    {
        if (headers.Count == 0) return -1;

        if (cardGuid is { } guid)
        {
            if (selectedIndex >= 0 && selectedIndex < headers.Count
                && HeaderMatchesGuid(headers[selectedIndex], targetType, card, guid))
                return selectedIndex;
            for (var i = 0; i < headers.Count; i++)
                if (HeaderMatchesGuid(headers[i], targetType, card, guid))
                    return i;
        }

        if (selectedIndex >= 0 && selectedIndex < headers.Count
            && HeaderMatchesIdentity(headers[selectedIndex], targetType, card))
            return selectedIndex;
        for (var i = 0; i < headers.Count; i++)
            if (HeaderMatchesIdentity(headers[i], targetType, card))
                return i;

        return -1;
    }

    private static int FindMatchingProfileIndex(
        IReadOnlyList<StoredHfCard> cards,
        int selectedIndex,
        TagSpecificType targetType,
        CardSave card,
        Guid? cardGuid)
    {
        if (cards.Count == 0) return -1;

        if (cardGuid is { } guid)
        {
            if (selectedIndex >= 0 && selectedIndex < cards.Count
                && ProfileMatchesGuid(cards[selectedIndex], targetType, card, guid))
                return selectedIndex;
            for (var i = 0; i < cards.Count; i++)
                if (ProfileMatchesGuid(cards[i], targetType, card, guid))
                    return i;
        }

        if (selectedIndex >= 0 && selectedIndex < cards.Count
            && ProfileMatchesIdentity(cards[selectedIndex], targetType, card))
            return selectedIndex;
        for (var i = 0; i < cards.Count; i++)
            if (ProfileMatchesIdentity(cards[i], targetType, card))
                return i;

        return -1;
    }

    private static bool HeaderMatchesGuid(HfProfileHeader header, TagSpecificType targetType, CardSave card, Guid guid) =>
        header.Meta?.CardId == guid && header.Type == targetType && header.Uid.AsSpan().SequenceEqual(card.Uid);

    private static bool HeaderMatchesIdentity(HfProfileHeader header, TagSpecificType targetType, CardSave card) =>
        header.Type == targetType && header.Uid.AsSpan().SequenceEqual(card.Uid) && header.Sak == card.Sak;

    private static bool ProfileMatchesGuid(StoredHfCard stored, TagSpecificType targetType, CardSave card, Guid guid) =>
        stored.Meta?.CardId == guid && stored.Card.Type == targetType && stored.Card.Uid.AsSpan().SequenceEqual(card.Uid);

    private static bool ProfileMatchesIdentity(StoredHfCard stored, TagSpecificType targetType, CardSave card) =>
        stored.Card.Type == targetType && stored.Card.Uid.AsSpan().SequenceEqual(card.Uid) && stored.Card.Sak == card.Sak;

    private static bool ProfileMatches(StoredHfCard stored, TagSpecificType targetType, CardSave card, Guid? cardGuid) =>
        (cardGuid is { } guid && ProfileMatchesGuid(stored, targetType, card, guid))
        || ProfileMatchesIdentity(stored, targetType, card);

    /// <summary>Groups captured logs by block and key type in sector order.</summary>
    public static IReadOnlyList<Mfkey32NonceGroup> SummarizeLogs(IReadOnlyList<DetectionLog> logs)
    {
        if (logs.Count == 0)
            return [];

        return logs
            .GroupBy(l => (l.Block, l.KeyType))
            .Select(g => new Mfkey32NonceGroup(
                MifareClassic.SectorOfBlock(g.Key.Block),
                g.Key.Block,
                g.Key.KeyType,
                g.Select(x => (x.NtHex, x.NrHex, x.ArHex)).Distinct().Count(),
                g.Count()))
            .OrderBy(x => x.Sector)
            .ThenBy(x => x.Block)
            .ThenBy(x => x.KeyType)
            .ToList();
    }

    /// <summary>True when at least one (Block, KeyType, Uid) group has at least two distinct exchanges.</summary>
    public static bool HasRecoverablePair(IReadOnlyList<DetectionLog> logs)
    {
        return logs
            .GroupBy(l => (l.Block, l.KeyType, l.UidHex))
            .Any(g => g.Select(x => (x.NtHex, x.NrHex, x.ArHex)).Distinct().Count() >= 2);
    }

    /// <summary>Waits until <paramref name="uid"/> is presented on the RF reader antenna.</summary>
    public static async Task WaitForCardAsync(
        ChameleonClient client,
        byte[] uid,
        CancellationToken ct,
        TimeSpan? pollInterval = null)
    {
        var delay = pollInterval ?? TimeSpan.FromMilliseconds(350);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var tags = await client.Hf14aScanAsync(ct);
                if (tags.Count > 0 && tags[0].Uid.AsSpan().SequenceEqual(uid))
                    return;
            }
            catch (ChameleonException ex) when (ex.Status == Status.HfTagNo)
            {
            }

            await Task.Delay(delay, ct);
        }
    }
}
