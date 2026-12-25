using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services;

/// <summary>
/// Exports and imports a Chameleon device's full state (all eight emulation slots,
/// emulator settings, LF card cycles, active slot, operating mode, and device settings)
/// and persists pending backups locally across firmware updates.
/// </summary>
public static class DeviceBackupService
{
    public const string PendingFirmwareBackupStoreKey = "firmware-update-backup";
    public const int DefaultSleepTimeoutSeconds = 8;

    /// <summary>Reads all settings and all eight slots from the connected Chameleon.</summary>
    public static Task<DeviceBackup> ExportFromDeviceAsync(ChameleonClient client, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        return client.WithSlotLockAsync(async () =>
        {
            var info = await client.GetDeviceInfoAsync(ct).ConfigureAwait(false);
            var settings = await ReadDeviceSettingsAsync(client, ct).ConfigureAwait(false);

            var initialActive = await ReadOrDefaultAsync(() => client.GetActiveSlotAsync(ct), 1).ConfigureAwait(false);
            var currentActive = initialActive;
            var slotCmds = await client.SupportsSlotScopedCommandsAsync(ct).ConfigureAwait(false);
            var slotInfos = await client.GetAllSlotsAsync(ct).ConfigureAwait(false);
            // The legacy position response cannot represent native lists with more than eight cards.
            await client.ReadLfCyclesAsync(slotInfos, includePosition: false, ct).ConfigureAwait(false);

            var slotContents = new List<SlotContent>(DeviceBackup.SlotCount);
            try
            {
                foreach (var slot in slotInfos.OrderBy(s => s.Index))
                {
                    ct.ThrowIfCancellationRequested();
                    if (slot.HfType == TagSpecificType.Undefined && slot.LfType == TagSpecificType.Undefined)
                    {
                        slotContents.Add(new SlotContent(slot.Index, null, null, SlotEmulatorSettings.None, null));
                        continue;
                    }

                    if (!slotCmds && currentActive != slot.Index)
                    {
                        await client.SetActiveSlotAsync(slot.Index, ct).ConfigureAwait(false);
                        currentActive = slot.Index;
                    }

                    SlotSide? hf = null;
                    if (slot.HfType != TagSpecificType.Undefined)
                    {
                        var card = slotCmds
                            ? await client.ReadCardFromSlotAsync(slot, TagSenseType.Hf, ct: ct).ConfigureAwait(false)
                            : await client.ReadActiveSlotCardAsync(slot, TagSenseType.Hf, ct: ct).ConfigureAwait(false);
                        hf = new SlotSide(card, slot.HfNick, slot.HfColor, slot.HfEnabled);
                    }

                    SlotSide? lf = null;
                    if (slot.LfType != TagSpecificType.Undefined)
                    {
                        var card = slotCmds
                            ? await client.ReadCardFromSlotAsync(slot, TagSenseType.Lf, ct: ct).ConfigureAwait(false)
                            : await client.ReadActiveSlotCardAsync(slot, TagSenseType.Lf, ct: ct).ConfigureAwait(false);
                        lf = new SlotSide(card, slot.LfNick, slot.LfColor, slot.LfEnabled);
                    }

                    var emulator = await client.ReadEmulatorSettingsAsync(slot, ct).ConfigureAwait(false);
                    var lfCycle = slot.LfCycle;
                    if (lfCycle is null && slot.LfType != TagSpecificType.Undefined
                        && LfCycleCard.CanCycle(slot.LfType)
                        && slot.LfFrequencyHz != LfFrequencies.DefaultHz)
                    {
                        lfCycle = new LfCardCycle([]) { PrimaryFrequencyHz = slot.LfFrequencyHz };
                    }

                    var hfProfiles = await client.GetHfProfilesAsync(slot.Index, ct).ConfigureAwait(false);
                    if (hfProfiles is not { IsStored: true }) hfProfiles = null;
                    var lfProfiles = await client.GetLfProfilesAsync(slot.Index, ct).ConfigureAwait(false);
                    // The legacy cycle is a truncated projection of a stored LF profile list.
                    if (lfProfiles is not null) lfCycle = null;
                    slotContents.Add(new SlotContent(slot.Index, hf, lf, emulator, lfCycle, hfProfiles, lfProfiles));
                }
            }
            finally
            {
                if (currentActive != initialActive && initialActive is >= 1 and <= DeviceBackup.SlotCount && !client.Connection.IsClosed)
                {
                    try { await client.SetActiveSlotAsync(initialActive, CancellationToken.None).ConfigureAwait(false); }
                    catch { /* best effort on cancellation or disconnect */ }
                }
            }

            return new DeviceBackup(
                ExportedAt: DateTimeOffset.UtcNow,
                ChipId: info.ChipId,
                Model: info.Model,
                FirmwareVersion: info.FullFirmwareVersion,
                ActiveSlot: Math.Clamp(initialActive, 1, DeviceBackup.SlotCount),
                Mode: info.Mode,
                Settings: settings,
                Slots: slotContents);
        }, ct);
    }

    /// <summary>
    /// Writes all eight slots, active slot, device settings, and operating mode from
    /// <paramref name="backup"/> to the connected Chameleon, persisting both slots and settings to flash.
    /// </summary>
    public static Task ImportToDeviceAsync(ChameleonClient client, DeviceBackup backup, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(backup);

        return client.WithSlotLockAsync(async () =>
        {
            var caps = await client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            var byIndex = backup.Slots.ToDictionary(s => s.Index);
            if (backup.Slots.Any(slot => slot.HfProfiles is { Cards.Length: > 0 }) && !caps.Contains((ushort)Command.HfSelectProfile) ||
                backup.Slots.Any(slot => slot.LfProfiles is { Cards.Length: > 0 }) && !caps.Contains((ushort)Command.LfSelectProfile))
                throw new NotSupportedException(ChameLab.Localization.Strings.Profiles_Unsupported);

            for (var index = 1; index <= DeviceBackup.SlotCount; index++)
            {
                ct.ThrowIfCancellationRequested();
                var content = byIndex.TryGetValue(index, out var slot)
                    ? slot
                    : new SlotContent(index, null, null, SlotEmulatorSettings.None, null);
                await WriteSlotForImportAsync(client, caps, index, content, ct).ConfigureAwait(false);
            }

            if (backup.ActiveSlot is >= 1 and <= DeviceBackup.SlotCount)
            {
                await client.SetActiveSlotAsync(backup.ActiveSlot, ct).ConfigureAwait(false);
                await client.SaveSlotConfigAsync(ct).ConfigureAwait(false);
            }

            await WriteDeviceSettingsAsync(client, backup.Settings, ct).ConfigureAwait(false);
            await client.SetDeviceModeAsync(backup.Mode, ct).ConfigureAwait(false);
        }, ct);
    }

    private static async Task<T> ReadOrDefaultAsync<T>(Func<Task<T>> read, T fallback)
    {
        try { return await read().ConfigureAwait(false); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { return fallback; }
    }

    private static async Task WriteIfSupportedAsync(Func<Task> write)
    {
        try { await write().ConfigureAwait(false); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { /* older firmware */ }
    }

    private static async Task<DeviceSettingsBackup> ReadDeviceSettingsAsync(ChameleonClient client, CancellationToken ct)
    {
        var anim = await ReadOrDefaultAsync(() => client.GetAnimationModeAsync(ct), AnimationMode.Full).ConfigureAwait(false);
        var sleep = await ReadOrDefaultAsync(() => client.GetSleepTimeoutAsync(ct), DefaultSleepTimeoutSeconds).ConfigureAwait(false);
        var aShort = await ReadOrDefaultAsync(() => client.GetButtonConfigAsync(ButtonType.A, longPress: false, ct), ButtonPressFunction.NextSlot).ConfigureAwait(false);
        var bShort = await ReadOrDefaultAsync(() => client.GetButtonConfigAsync(ButtonType.B, longPress: false, ct), ButtonPressFunction.PrevSlot).ConfigureAwait(false);
        var aLong = await ReadOrDefaultAsync(() => client.GetButtonConfigAsync(ButtonType.A, longPress: true, ct), ButtonPressFunction.Clone).ConfigureAwait(false);
        var bLong = await ReadOrDefaultAsync(() => client.GetButtonConfigAsync(ButtonType.B, longPress: true, ct), ButtonPressFunction.Battery).ConfigureAwait(false);

        int? threshold = null;
        try { threshold = await client.GetLongPressThresholdAsync(ct).ConfigureAwait(false); }
        catch (ChameleonException) { /* older firmware */ }

        bool? buttonWakeLock = null;
        try { buttonWakeLock = await client.GetButtonWakeLockAsync(ct).ConfigureAwait(false); }
        catch (ChameleonException) { /* older firmware */ }

        bool? blePairing = null;
        string? blePin = null;
        try
        {
            blePairing = await client.GetBlePairingEnableAsync(ct).ConfigureAwait(false);
            try
            {
                var key = await client.GetBlePairingKeyAsync(ct).ConfigureAwait(false);
                if (key.Length == 6 && key.All(char.IsAsciiDigit)) blePin = key;
            }
            catch (ChameleonException) { /* older firmware */ }
        }
        catch (ChameleonException) { /* lite / older firmware */ }

        return new DeviceSettingsBackup(anim, sleep, aShort, bShort, aLong, bLong, threshold, blePairing, blePin, buttonWakeLock);
    }

    private static async Task WriteDeviceSettingsAsync(ChameleonClient client, DeviceSettingsBackup settings, CancellationToken ct)
    {
        await WriteIfSupportedAsync(() => client.SetAnimationModeAsync(settings.AnimationMode, ct)).ConfigureAwait(false);
        await WriteIfSupportedAsync(() => client.SetSleepTimeoutAsync(Math.Clamp(settings.SleepTimeout, 5, 60), ct)).ConfigureAwait(false);
        await WriteIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.A, false, settings.ButtonAShort, ct)).ConfigureAwait(false);
        await WriteIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.B, false, settings.ButtonBShort, ct)).ConfigureAwait(false);
        await WriteIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.A, true, settings.ButtonALong, ct)).ConfigureAwait(false);
        await WriteIfSupportedAsync(() => client.SetButtonConfigAsync(ButtonType.B, true, settings.ButtonBLong, ct)).ConfigureAwait(false);

        if (settings.LongPressThreshold is { } threshold)
        {
            try { await client.SetLongPressThresholdAsync(Math.Clamp(threshold, 100, 2000), ct).ConfigureAwait(false); }
            catch (ChameleonException) { /* older firmware */ }
        }

        if (settings.ButtonWakeLock is { } wakeLock)
        {
            try { await client.SetButtonWakeLockAsync(wakeLock, ct).ConfigureAwait(false); }
            catch (ChameleonException) { /* older firmware */ }
        }

        if (settings.BlePairingEnabled is { } blePairing)
        {
            try { await client.SetBlePairingEnableAsync(blePairing, ct).ConfigureAwait(false); }
            catch (ChameleonException) { /* lite / older firmware */ }
        }

        if (settings.BlePin is { Length: 6 } pin && pin.All(char.IsAsciiDigit))
        {
            try { await client.SetBlePairingKeyAsync(pin, ct).ConfigureAwait(false); }
            catch (ChameleonException) { /* lite / older firmware */ }
        }

        await WriteIfSupportedAsync(() => client.SaveSettingsAsync(ct)).ConfigureAwait(false);
    }

    internal static async Task WriteSlotForImportAsync(
        ChameleonClient client, IReadOnlyList<ushort> caps, int slotIndex, SlotContent content, CancellationToken ct)
    {
        foreach (var (sense, side) in new[] { (TagSenseType.Hf, content.Hf), (TagSenseType.Lf, content.Lf) })
        {
            var restoredProfiles = false;
            if (sense == TagSenseType.Hf && content.HfProfiles is { } hfProfiles && caps.Contains((ushort)Command.HfSelectProfile))
            {
                var current = await client.GetHfProfilesAsync(slotIndex, ct).ConfigureAwait(false);
                await client.SetHfProfilesAsync(slotIndex, StoredCardLists.ReuseHfRecords(hfProfiles, current), ct).ConfigureAwait(false);
                restoredProfiles = true;
            }
            if (sense == TagSenseType.Lf && content.LfProfiles is { } lfProfiles && caps.Contains((ushort)Command.LfSelectProfile))
            {
                var current = await client.GetLfProfilesAsync(slotIndex, ct).ConfigureAwait(false);
                await client.SetLfProfilesAsync(slotIndex, lfProfiles with { Revision = current?.Revision ?? 0 }, ct).ConfigureAwait(false);
                restoredProfiles = true;
            }
            if (side is null)
            {
                if (restoredProfiles) continue;
                try { await client.DeleteSlotSenseTypeAsync(slotIndex, sense, ct).ConfigureAwait(false); }
                catch (ChameleonException) { /* already empty */ }
                continue;
            }

            if (!restoredProfiles)
            {
                // An explicit backup restore may replace a manual list with a legacy single card.
                if ((sense == TagSenseType.Hf && await client.SupportsManualHfProfilesAsync(ct).ConfigureAwait(false)) ||
                    (sense == TagSenseType.Lf && await client.SupportsManualLfProfilesAsync(ct).ConfigureAwait(false)))
                    await client.DeleteSlotSenseTypeAsync(slotIndex, sense, ct).ConfigureAwait(false);
                await client.LoadCardToSlotAsync(side.Card, slotIndex, ct: ct).ConfigureAwait(false);
            }
            if (string.IsNullOrEmpty(side.Nick))
            {
                try { await client.DeleteSlotNickAsync(slotIndex, sense, ct).ConfigureAwait(false); }
                catch (ChameleonException) { }
            }
            else
            {
                await client.SetSlotNickAsync(slotIndex, sense, ClampNick(side.Nick), ct).ConfigureAwait(false);
            }

            try
            {
                if (side.ColorMode is { } mode)
                    await client.SetSlotColorModeAsync(slotIndex, sense, mode, side.Color, ct).ConfigureAwait(false);
                else
                    await client.SetSlotColorAsync(slotIndex, sense, side.Color, ct).ConfigureAwait(false);
            }
            catch (ChameleonException) { /* older firmware: no per-card LED colors */ }

            await client.SetSlotEnableAsync(slotIndex, sense, side.Enabled, ct).ConfigureAwait(false);
        }

        if (content.HfProfiles is null && content.Hf is not null && content.Emulator != SlotEmulatorSettings.None)
        {
            await client.ApplyEmulatorSettingsAsync(slotIndex, content.Emulator, ct).ConfigureAwait(false);
        }

        if (content.LfProfiles is null && content.Lf is not null)
        {
            if (caps.Contains((ushort)Command.LfSetSlotCycle) || caps.Contains((ushort)Command.LfSetCycle))
            {
                var cycle = content.LfCycle ?? new LfCardCycle([]);
                await client.SetLfCycleAsync(slotIndex, cycle, ct).ConfigureAwait(false);
            }
            else if (content.LfCycle is { PrimaryFrequencyHz: var hz } && hz != LfFrequencies.DefaultHz
                && (caps.Contains((ushort)Command.LfSetSlotFreq) || caps.Contains((ushort)Command.LfSetFrequency)))
            {
                await client.SetLfFrequenciesAsync(slotIndex, [hz], ct).ConfigureAwait(false);
            }
        }

        await client.SaveSlotConfigAsync(ct).ConfigureAwait(false);
    }

    private static string ClampNick(string nick)
    {
        while (Encoding.UTF8.GetByteCount(nick) > 32) nick = nick[..^1];
        return nick;
    }

    /// <summary>Persists a pre-firmware-update device backup locally so it survives restarts or BLE sleep.</summary>
    public static void SavePendingFirmwareBackup(IKeyValueStore store, DeviceBackup backup)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(backup);
        var envelope = new JsonObject
        {
            ["pendingRestore"] = true,
            ["chipId"] = backup.ChipId,
            ["backup"] = backup.ToJson(),
        };
        store.Write(PendingFirmwareBackupStoreKey, envelope.ToJsonString());
    }

    /// <summary>
    /// Returns the locally saved pre-firmware-update backup if one is pending restoration
    /// for <paramref name="chipId"/>, otherwise null.
    /// </summary>
    public static DeviceBackup? TryLoadPendingFirmwareBackup(IKeyValueStore store, string? chipId)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrEmpty(chipId)) return null;
        var raw = store.Read(PendingFirmwareBackupStoreKey);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            if (JsonNode.Parse(raw) is not JsonObject obj) return null;
            if ((bool?)obj["pendingRestore"] != true) return null;
            var savedChipId = (string?)obj["chipId"];
            if (!string.Equals(savedChipId, chipId, StringComparison.OrdinalIgnoreCase)) return null;
            return obj["backup"] is JsonObject backupObj ? DeviceBackup.FromJson(backupObj) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Clears the locally stored pending pre-firmware-update backup after restoration.</summary>
    public static void ClearPendingFirmwareBackup(IKeyValueStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        store.Write(PendingFirmwareBackupStoreKey, "{}");
    }
}
