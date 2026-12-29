using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Services;
using ChameLab.Localization;
using ChameLab.Transport;

namespace ChameLab.Protocol;

/// <summary>
/// Typed, high-level command API over a <see cref="ChameleonConnection"/>.
/// Each method mirrors a reference-client call and returns decoded results.
/// </summary>
public sealed partial class ChameleonClient(ChameleonConnection conn)
{
    public ChameleonConnection Connection => conn;

    /// <summary>Read state, optionally enabling/disabling unsolicited events for this transport session.</summary>
    public async Task<DeviceState> GetDeviceStateAsync(bool? subscribe = null, CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.DeviceState, Status.Success,
            subscribe is { } enabled ? [(byte)(enabled ? 1 : 0)] : null, ct: ct);
        return DeviceState.Decode(frame.Data);
    }

    /// <summary>Reads device storage statistics, or returns null when firmware lacks the command.</summary>
    public async Task<DeviceStorageStats?> GetStorageStatsAsync(CancellationToken ct = default)
    {
        if (!await HasCommandAsync(Command.GetStorageStats, ct)) return null;
        var frame = await conn.SendExpectAsync(Command.GetStorageStats, Status.Success, ct: ct);
        return DeviceStorageStats.Decode(frame.Data);
    }

    public async Task<int[]> GetLfFrequenciesAsync(CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.LfGetFrequency, Status.Success, ct: ct);
        return LfCardCycle.DecodeFrequencies(frame.Data);
    }

    public async Task<int[]?[]> GetAllLfFrequenciesAsync(CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.LfGetAllFrequencies, Status.Success, ct: ct);
        return LfCardCycle.DecodeAllFrequencies(frame.Data);
    }

    public Task SetLfFrequenciesAsync(ReadOnlySpan<int> freqsHz, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.LfSetFrequency, Status.Success, LfCardCycle.EncodeFrequencies(freqsHz), ct: ct);

    public async Task<LfCyclePosition> GetLfCyclePositionAsync(CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.LfGetCyclePos, Status.Success, ct: ct);
        return LfCyclePosition.Decode(frame.Data);
    }

    public async Task<LfCardCycle> GetLfCycleAsync(CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.LfGetCycle, Status.Success, ct: ct);
        var cycle = LfCardCycle.Decode(frame.Data);
        var caps = await GetCapabilitiesAsync(ct);
        if (caps.Contains((ushort)Command.LfGetCycleMode))
        {
            var mode = await conn.SendExpectAsync(Command.LfGetCycleMode, Status.Success, ct: ct);
            cycle = cycle.WithMode(mode.Data);
        }
        if (caps.Contains((ushort)Command.LfGetFrequency))
        {
            var freqs = await GetLfFrequenciesAsync(ct);
            cycle = cycle.WithFrequencies(freqs);
        }
        return cycle;
    }

    /// <summary>
    /// The cycle of every slot (index 0 = slot 1; null where the slot has no emulated LF card),
    /// read without switching the active slot.
    /// </summary>
    public async Task<LfCardCycle?[]> GetAllLfCyclesAsync(CancellationToken ct = default)
    {
        var frame = await conn.SendExpectAsync(Command.LfGetAllCycles, Status.Success, ct: ct);
        var cycles = LfCardCycle.DecodeAll(frame.Data);
        var caps = await GetCapabilitiesAsync(ct);
        if (caps.Contains((ushort)Command.LfGetAllCycleModes))
        {
            var modes = (await conn.SendExpectAsync(Command.LfGetAllCycleModes, Status.Success, ct: ct)).Data;
            if (modes.Length != cycles.Length * LfCardCycle.ModeSize)
                throw new ArgumentException("Invalid LF card cycle modes response.");
            for (var i = 0; i < cycles.Length; i++)
                cycles[i] = cycles[i]?.WithMode(modes.AsSpan(i * LfCardCycle.ModeSize, LfCardCycle.ModeSize));
        }
        if (caps.Contains((ushort)Command.LfGetAllFrequencies))
        {
            var freqs = await GetAllLfFrequenciesAsync(ct);
            if (freqs.Length != cycles.Length)
                throw new ArgumentException("Invalid LF card frequencies response.");
            for (var i = 0; i < cycles.Length; i++)
                if (freqs[i] is { } slotFreqs)
                    cycles[i] = cycles[i]?.WithFrequencies(slotFreqs);
        }
        return cycles;
    }

    /// <summary>
    /// Sets the active slot's extra LF cards and, where the firmware has modes and there is a list
    /// to switch, how they are switched. Firmware without modes switches on each field appearance.
    /// Also applies per-card LF frequencies where the firmware supports them.
    /// </summary>
    public async Task SetLfCycleAsync(LfCardCycle cycle, CancellationToken ct = default)
    {
        var mode = cycle.EncodeMode(); // Validate before any slot writes.
        var freqs = LfCardCycle.EncodeFrequencies(cycle.AllFrequenciesHz);
        await conn.SendExpectAsync(Command.LfSetCycle, Status.Success, cycle.Encode(), ct: ct);
        var caps = await GetCapabilitiesAsync(ct);
        if (cycle.Extras.Length > 0 && caps.Contains((ushort)Command.LfSetCycleMode))
            await conn.SendExpectAsync(Command.LfSetCycleMode, Status.Success, mode, ct: ct);
        if (caps.Contains((ushort)Command.LfSetFrequency))
            await conn.SendExpectAsync(Command.LfSetFrequency, Status.Success, freqs, ct: ct);
    }

    /// <summary>
    /// Runs a slot transaction exclusively on the connection, including against state reads and
    /// console commands. Reentrant in the owning async flow; one connection gate avoids lock inversion.
    /// </summary>
    public Task WithSlotLockAsync(Func<Task> work, CancellationToken ct = default) =>
        WithSlotLockAsync(async () => { await work(); return true; }, ct);

    public async Task<T> WithSlotLockAsync<T>(Func<Task<T>> work, CancellationToken ct = default)
    {
        T result = default!;
        await conn.RunExclusiveAsync(async () => result = await work(), ct);
        return result;
    }

    // ---- Device info ---------------------------------------------------

    public async Task<string> GetAppVersionAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetAppVersion, Status.Success, ct: ct);
        return f.Data.Length >= 2 ? $"{f.Data[0]}.{f.Data[1]}" : "?";
    }

    public async Task<string> GetGitVersionAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetGitVersion, Status.Success, ct: ct);
        return Encoding.UTF8.GetString(f.Data);
    }

    /// <summary>The full firmware version (<c>v2.3.2-cl</c>), from the git version when it names a release.</summary>
    public async Task<string> GetFullVersionAsync(CancellationToken ct = default)
    {
        var app = await GetAppVersionAsync(ct);
        string git;
        try { git = await GetGitVersionAsync(ct); } catch (ChameleonException) { git = "-"; }
        return FirmwareVersion.Describe(git, app);
    }

    public async Task<DeviceModel> GetDeviceModelAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetDeviceModel, Status.Success, ct: ct);
        return (DeviceModel)(f.Data.Length > 0 ? f.Data[0] : 0);
    }

    public async Task<string> GetChipIdAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetDeviceChipId, Status.Success, ct: ct);
        return Convert.ToHexString(f.Data);
    }

    public async Task<string> GetAddressAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetDeviceAddress, Status.Success, ct: ct);
        return Convert.ToHexString(f.Data);
    }

    public async Task<DeviceMode> GetDeviceModeAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetDeviceMode, Status.Success, ct: ct);
        return (f.Data.Length > 0 && f.Data[0] != 0) ? DeviceMode.Reader : DeviceMode.Tag;
    }

    public Task SetDeviceModeAsync(DeviceMode mode, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.ChangeDeviceMode, Status.Success,
            [(byte)mode], ct: ct);

    public async Task<BatteryInfo> GetBatteryInfoAsync(CancellationToken ct = default)
    {
        // voltage[2] | percent[1] | condition[1]; older firmware rejects the command.
        var ex = await conn.SendAsync(Command.GetBatteryInfoEx, ct: ct);
        if (ex.Status == Status.Success && ex.Data.Length >= 4 && ex.Data[3] <= (byte)BatteryCondition.Excellent)
        {
            var millivolts = BinaryPrimitives.ReadUInt16BigEndian(ex.Data);
            // 0 mV: not measured yet (the first seconds after a reset), not a critical battery.
            return new BatteryInfo(millivolts, ex.Data[2], millivolts > 0 ? (BatteryCondition)ex.Data[3] : null);
        }

        var f = await conn.SendExpectAsync(Command.GetBatteryInfo, Status.Success, ct: ct);
        int mv = BinaryPrimitives.ReadUInt16BigEndian(f.Data);
        var pct = f.Data.Length > 2 ? f.Data[2] : 0;
        return new BatteryInfo(mv, pct);
    }

    private IReadOnlyList<ushort>? _capabilities;

    /// <summary>The commands the firmware supports once read (they can't change while connected), else null.</summary>
    public IReadOnlyList<ushort>? Capabilities => _capabilities;

    public async Task<IReadOnlyList<ushort>> GetCapabilitiesAsync(CancellationToken ct = default)
    {
        if (_capabilities is { } known) return known;
        var f = await conn.SendAsync(Command.GetDeviceCapabilities, ct: ct);
        var list = new List<ushort>();
        if (f.Status == Status.Success)
            for (var i = 0; i + 1 < f.Data.Length; i += 2)
                list.Add(BinaryPrimitives.ReadUInt16BigEndian(f.Data.AsSpan(i)));
        return _capabilities = list;
    }

    /// <summary>
    /// Legacy IDs used by older ChameLab firmware (&lt;= 2.5.56-cl.dev.2) before those
    /// commands moved to the reserved 2900 / 3900-3906 ranges to avoid colliding with
    /// upstream and other forks. Fallback is only allowed when the connected firmware
    /// advertises a ChameLab-only capability (<see cref="Command.SetSlotColor"/>, 1900)
    /// so non-ChameLab firmware with unrelated commands on those legacy IDs is never mis-invoked.
    /// </summary>
    internal static bool TryGetLegacyChameLabCommand(Command command, out Command legacy)
    {
        ushort id = command switch
        {
            Command.Mf1EncNestedWithKey => 2023,
            Command.IdteckScan => 3022,
            Command.LfSniffChunk => 3032,
            Command.Em410xWriteToEm4x05 => 3034,
            Command.LfAutoScan => 3037,
            Command.Pcf7931Read => 3038,
            Command.Pcf7931Write => 3039,
            _ => 0,
        };
        legacy = (Command)id;
        return id != 0;
    }

    internal static bool IsChameLabFirmware(IReadOnlyList<ushort> capabilities) =>
        capabilities.Contains((ushort)Command.SetSlotColor);

    /// <summary>
    /// Returns whether <paramref name="capabilities"/> supports <paramref name="command"/>,
    /// including its pre-relocation legacy ID on older ChameLab firmware.
    /// </summary>
    public static bool SupportsChameLabCommand(IReadOnlyList<ushort> capabilities, Command command) =>
        capabilities.Contains((ushort)command) ||
        (TryGetLegacyChameLabCommand(command, out var legacy) &&
         IsChameLabFirmware(capabilities) &&
         capabilities.Contains((ushort)legacy));

    internal Command ResolveCachedChameLabCommand(Command command)
    {
        if (_capabilities is { Count: > 0 } caps &&
            !caps.Contains((ushort)command) &&
            TryGetLegacyChameLabCommand(command, out var legacy) &&
            IsChameLabFirmware(caps) &&
            caps.Contains((ushort)legacy))
            return legacy;
        return command;
    }

    internal async Task<Command?> ResolveSupportedChameLabCommandAsync(Command command, CancellationToken ct = default)
    {
        var caps = await GetCapabilitiesAsync(ct);
        if (caps.Contains((ushort)command)) return command;
        if (TryGetLegacyChameLabCommand(command, out var legacy) &&
            IsChameLabFirmware(caps) &&
            caps.Contains((ushort)legacy))
            return legacy;
        return null;
    }

    internal async Task<ChameleonFrame> SendChameLabAsync(Command command, byte[]? data = null,
        int timeoutMs = 2000, CancellationToken ct = default)
    {
        var wire = ResolveCachedChameLabCommand(command);
        var frame = await conn.SendAsync(wire, data, timeoutMs: timeoutMs, ct: ct);
        if (wire == command &&
            frame.Status is Status.InvalidCmd or Status.NotImplemented &&
            TryGetLegacyChameLabCommand(command, out var legacy))
        {
            var caps = await GetCapabilitiesAsync(ct);
            if (!caps.Contains((ushort)command) && IsChameLabFirmware(caps) && caps.Contains((ushort)legacy))
                return await conn.SendAsync(legacy, data, timeoutMs: timeoutMs, ct: ct);
        }
        return frame;
    }

    internal async Task<ChameleonFrame> SendChameLabExpectAsync(Command command, Status expected,
        byte[]? data = null, int timeoutMs = 2000, CancellationToken ct = default)
    {
        var frame = await SendChameLabAsync(command, data, timeoutMs, ct);
        if (frame.Status != expected)
            throw new ChameleonException($"{command} returned {frame.Status.Describe()}.", frame.Status);
        return frame;
    }

    /// <summary>Gathers everything needed for the dashboard in one call.</summary>
    public async Task<DeviceInfo> GetDeviceInfoAsync(CancellationToken ct = default)
    {
        var fw = await GetAppVersionAsync(ct);
        string git;
        try { git = await GetGitVersionAsync(ct); } catch { git = "-"; }
        DeviceModel model;
        try { model = await GetDeviceModelAsync(ct); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { model = DeviceModel.Ultra; }
        string chip;
        try { chip = await GetChipIdAsync(ct); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { chip = string.Empty; }
        string addr;
        try { addr = await GetAddressAsync(ct); } catch { addr = "-"; }
        DeviceMode mode;
        try { mode = await GetDeviceModeAsync(ct); }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { mode = DeviceMode.Tag; }
        var colors = false;
        var colorModes = false;
        try
        {
            var caps = await GetCapabilitiesAsync(ct);
            colors = caps.Contains((ushort)Command.SetSlotColor);
            colorModes = caps.Contains((ushort)Command.SetSlotColorMode);
        }
        catch { /* older firmware */ }
        return new DeviceInfo
        {
            FirmwareVersion = fw,
            GitVersion = git,
            Model = model,
            ChipId = chip,
            Address = addr,
            Mode = mode,
            SupportsSlotColors = colors,
            SupportsSlotColorModes = colorModes,
        };
    }

    // ---- Slots ---------------------------------------------------------

    public async Task<int> GetActiveSlotAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetActiveSlot, Status.Success, ct: ct);
        return (f.Data.Length > 0 ? f.Data[0] : 0) + 1; // fw 0-based → 1-based
    }

    public Task SetActiveSlotAsync(int slot1Based, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetActiveSlot, Status.Success,
            [(byte)(slot1Based - 1)], ct: ct);

    /// <summary>Reads type + enable + nick for all 8 slots and marks the active one.</summary>
    public async Task<IReadOnlyList<SlotInfo>> GetAllSlotsAsync(CancellationToken ct = default)
    {
        var slots = new List<SlotInfo>(8);
        for (var i = 1; i <= 8; i++)
            slots.Add(new SlotInfo { Index = i });

        var info = await conn.SendExpectAsync(Command.GetSlotInfo, Status.Success, ct: ct);
        for (var i = 0; i < 8 && (i * 4 + 3) < info.Data.Length; i++)
        {
            slots[i].HfType = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(info.Data.AsSpan(i * 4));
            slots[i].LfType = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(info.Data.AsSpan(i * 4 + 2));
        }

        try
        {
            var en = await conn.SendExpectAsync(Command.GetEnabledSlots, Status.Success, ct: ct);
            if (en.Data.Length == 8)
            {
                for (var i = 0; i < 8; i++)
                {
                    slots[i].HfEnabled = en.Data[i] != 0 && slots[i].HfType != TagSpecificType.Undefined;
                    slots[i].LfEnabled = en.Data[i] != 0 && slots[i].LfType != TagSpecificType.Undefined;
                }
            }
            else
            {
                for (var i = 0; i < 8 && (i * 2 + 1) < en.Data.Length; i++)
                {
                    slots[i].HfEnabled = en.Data[i * 2] != 0;
                    slots[i].LfEnabled = en.Data[i * 2 + 1] != 0;
                }
            }
        }
        catch
        {
            foreach (var slot in slots)
            {
                slot.HfEnabled = slot.HfType != TagSpecificType.Undefined;
                slot.LfEnabled = slot.LfType != TagSpecificType.Undefined;
            }
        }

        try
        {
            var nicks = await conn.SendExpectAsync(Command.GetAllSlotNicks, Status.Success, ct: ct);
            ParseNicks(nicks.Data, slots);
        }
        catch (ChameleonException ex) when (ex.IsUnsupportedCommand)
        {
            await ReadSlotNicksIndividuallyAsync(slots, ct);
        }
        catch { /* older firmware */ }

        try
        {
            var colors = await conn.SendExpectAsync(Command.GetAllSlotColors, Status.Success, ct: ct);
            for (var i = 0; i < 8 && (i * 6 + 5) < colors.Data.Length; i++)
            {
                slots[i].HfColor = SlotColorFromBytes(colors.Data.AsSpan(i * 6, 3));
                slots[i].LfColor = SlotColorFromBytes(colors.Data.AsSpan(i * 6 + 3, 3));
            }
        }
        catch { /* older firmware */ }

        try
        {
            if (await HasCommandAsync(Command.GetAllSlotColorModes, ct))
            {
                var modes = await conn.SendExpectAsync(Command.GetAllSlotColorModes, Status.Success, ct: ct);
                for (var i = 0; i < 8 && (i * 2 + 1) < modes.Data.Length; i++)
                {
                    slots[i].HfColorMode = ParseColorMode(modes.Data[i * 2]);
                    slots[i].LfColorMode = ParseColorMode(modes.Data[i * 2 + 1]);
                }
            }
        }
        catch { /* older firmware */ }

        try
        {
            var active = await GetActiveSlotAsync(ct);
            if (active is >= 1 and <= 8) slots[active - 1].IsActive = true;
        }
        catch { /* ignore */ }

        return slots;
    }

    /// <summary>
    /// Reads the card cycle of every LF slot into <see cref="SlotInfo.LfCycle"/> in one
    /// command, without switching the active slot. Firmware without it has no card cycles.
    /// </summary>
    public Task ReadLfCyclesAsync(IReadOnlyList<SlotInfo> slots, CancellationToken ct = default) =>
        ReadLfCyclesAsync(slots, includePosition: true, ct);

    internal async Task ReadLfCyclesAsync(IReadOnlyList<SlotInfo> slots, bool includePosition, CancellationToken ct)
    {
        var lf = slots.Where(s => s.LfProfileCount == 0 && LfCycleCard.CanCycle(s.LfType)).ToList();
        if (lf.Count == 0) return;
        var caps = await GetCapabilitiesAsync(ct);
        if (caps.Contains((ushort)Command.LfGetAllCycles))
        {
            var all = await GetAllLfCyclesAsync(ct);
            foreach (var slot in lf)
            {
                slot.LfCycle = all[slot.Index - 1];
                slot.LfFrequencyHz = slot.LfCycle?.EffectivePrimaryFrequencyHz ?? LfFrequencies.DefaultHz;
                slot.LfCyclePosition = null;
            }
            if (includePosition && caps.Contains((ushort)Command.LfGetCyclePos) &&
                lf.FirstOrDefault(s => s.IsActive && s.LfCycle is { Extras.Length: > 0 }) is { } active)
            {
                try
                {
                    var pos = await GetLfCyclePositionAsync(ct);
                    if (pos.Count > 1) active.LfCyclePosition = pos.Index;
                }
                catch (ChameleonException) { }
            }
            return;
        }
        if (caps.Contains((ushort)Command.LfGetAllFrequencies))
        {
            var freqs = await GetAllLfFrequenciesAsync(ct);
            foreach (var slot in lf)
                slot.LfFrequencyHz = freqs[slot.Index - 1] is { Length: > 0 } f ? f[0] : LfFrequencies.DefaultHz;
        }
    }

    private static void ParseNicks(byte[] data, List<SlotInfo> slots)
    {
        var i = 0;
        for (var s = 0; s < 8 && i < data.Length; s++)
        {
            if (i < data.Length)
            {
                int hfLen = data[i++];
                if (hfLen > 0 && i + hfLen <= data.Length)
                    slots[s].HfNick = Encoding.UTF8.GetString(data, i, hfLen);
                i += hfLen;
            }
            if (i < data.Length)
            {
                int lfLen = data[i++];
                if (lfLen > 0 && i + lfLen <= data.Length)
                    slots[s].LfNick = Encoding.UTF8.GetString(data, i, lfLen);
                i += lfLen;
            }
        }
    }

    private async Task ReadSlotNicksIndividuallyAsync(List<SlotInfo> slots, CancellationToken ct)
    {
        for (var i = 0; i < slots.Count; i++)
        {
            var slot = slots[i];
            if (slot.HfType != TagSpecificType.Undefined)
            {
                var frame = await conn.SendAsync(Command.GetSlotTagNick, [(byte)i, (byte)TagSenseType.Hf], ct: ct);
                if (frame.Status is Status.InvalidCmd or Status.NotImplemented) return;
                if (frame.Status == Status.Success && frame.Data.Length > 0)
                    slot.HfNick = Encoding.UTF8.GetString(frame.Data);
            }
            if (slot.LfType != TagSpecificType.Undefined)
            {
                var frame = await conn.SendAsync(Command.GetSlotTagNick, [(byte)i, (byte)TagSenseType.Lf], ct: ct);
                if (frame.Status is Status.InvalidCmd or Status.NotImplemented) return;
                if (frame.Status == Status.Success && frame.Data.Length > 0)
                    slot.LfNick = Encoding.UTF8.GetString(frame.Data);
            }
        }
    }

    public Task SetSlotTagTypeAsync(int slot1Based, TagSpecificType type, CancellationToken ct = default)
    {
        var data = new byte[3];
        data[0] = (byte)(slot1Based - 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1), (ushort)type);
        return conn.SendExpectAsync(Command.SetSlotTagType, Status.Success, data, ct: ct);
    }

    public Task SetSlotEnableAsync(int slot1Based, TagSenseType sense, bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetSlotEnable, Status.Success,
            [(byte)(slot1Based - 1), (byte)sense, (byte)(enabled ? 1 : 0)], ct: ct);

    public Task SetSlotDataDefaultAsync(int slot1Based, TagSpecificType type, CancellationToken ct = default)
    {
        var data = new byte[3];
        data[0] = (byte)(slot1Based - 1);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1), (ushort)type);
        return conn.SendExpectAsync(Command.SetSlotDataDefault, Status.Success, data, ct: ct);
    }

    public Task SetSlotNickAsync(int slot1Based, TagSenseType sense, string name, CancellationToken ct = default)
    {
        var enc = Encoding.UTF8.GetBytes(name);
        if (enc.Length > 32) throw new ArgumentException(Strings.Device_NickTooLong);
        var data = new byte[2 + enc.Length];
        data[0] = (byte)(slot1Based - 1);
        data[1] = (byte)sense;
        enc.CopyTo(data, 2);
        return conn.SendExpectAsync(Command.SetSlotTagNick, Status.Success, data, ct: ct);
    }

    /// <summary>
    /// Sets the LED color the device shows for the slot's HF or LF card
    /// (#RRGGBB); null brings back the default HF/LF color. Not persisted until
    /// <see cref="SaveSlotConfigAsync"/>.
    /// </summary>
    public Task SetSlotColorAsync(int slot1Based, TagSenseType sense, string? color, CancellationToken ct = default)
    {
        var rgb = new byte[3];
        if (color is not null)
        {
            var hex = CardSave.NormalizeColor(color);
            rgb = Convert.FromHexString(hex.AsSpan(1));
        }
        return conn.SendExpectAsync(Command.SetSlotColor, Status.Success,
            [(byte)(slot1Based - 1), (byte)sense, rgb[0], rgb[1], rgb[2]], ct: ct);
    }

    /// <summary>
    /// Sets the LED color mode (Default, Card, or Custom) and fallback/custom RGB for a slot band.
    /// Falls back to <see cref="SetSlotColorAsync"/> on firmware without command 1908.
    /// </summary>
    public async Task SetSlotColorModeAsync(int slot1Based, TagSenseType sense, DeviceSlotColorMode mode,
        string? color, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.SetSlotColorMode, ct))
        {
            var rgb = new byte[3];
            if (mode != DeviceSlotColorMode.Default && color is not null)
            {
                var hex = CardSave.NormalizeColor(color);
                rgb = Convert.FromHexString(hex.AsSpan(1));
            }
            await conn.SendExpectAsync(Command.SetSlotColorMode, Status.Success,
                [(byte)(slot1Based - 1), (byte)sense, (byte)mode, rgb[0], rgb[1], rgb[2]], ct: ct);
            return;
        }
        await SetSlotColorAsync(slot1Based, sense, mode == DeviceSlotColorMode.Default ? null : color, ct);
    }

    private static DeviceSlotColorMode? ParseColorMode(byte value) =>
        value <= (byte)DeviceSlotColorMode.Custom ? (DeviceSlotColorMode)value : null;

    private static string? SlotColorFromBytes(ReadOnlySpan<byte> rgb) =>
        rgb[0] == 0 && rgb[1] == 0 && rgb[2] == 0 ? null : "#" + Convert.ToHexString(rgb);

    public Task DeleteSlotNickAsync(int slot1Based, TagSenseType sense, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.DeleteSlotTagNick, Status.Success,
            [(byte)(slot1Based - 1), (byte)sense], ct: ct);

    public Task SaveSlotConfigAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SlotDataConfigSave, Status.Success, ct: ct);

    /// <summary>Clears one frequency of a slot (removes its HF or LF tag).</summary>
    public Task DeleteSlotSenseTypeAsync(int slot1Based, TagSenseType sense, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.DeleteSlotSenseType, Status.Success,
            [(byte)(slot1Based - 1), (byte)sense], ct: ct);

    // ---- Emulator configuration (active slot) -------------------------

    public async Task<Mf1EmulatorConfig> GetMf1EmulatorConfigAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1GetEmulatorConfig, Status.Success, ct: ct);
        var d = f.Data;
        return new Mf1EmulatorConfig(
            Detection: d.Length > 0 && d[0] != 0,
            Gen1a: d.Length > 1 && d[1] != 0,
            Gen2: d.Length > 2 && d[2] != 0,
            BlockAntiColl: d.Length > 3 && d[3] != 0,
            WriteMode: (EmulatorWriteMode)(d.Length > 4 ? d[4] : 0));
    }

    public Task SetMf1Gen1aModeAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetGen1aMode, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public Task SetMf1Gen2ModeAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetGen2Mode, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public Task SetMf1BlockAntiCollModeAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetBlockAntiCollMode, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public Task SetMf1WriteModeAsync(EmulatorWriteMode mode, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetWriteMode, Status.Success, [(byte)mode], ct: ct);

    public async Task<bool> GetMf1DetectionEnableAsync(CancellationToken ct = default) =>
        (await GetMf1EmulatorConfigAsync(ct)).Detection;

    public Task SetMf1DetectionEnableAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetDetectionEnable, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    /// <summary>Number of MIFARE Classic auth nonces the emulator has captured (for mfkey32).</summary>
    public async Task<int> GetMf1DetectionCountAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1GetDetectionCount, Status.Success, ct: ct);
        return f.Data.Length >= 4 ? (int)BinaryPrimitives.ReadUInt32BigEndian(f.Data) : 0;
    }

    /// <summary>Reads captured auth nonce records starting at <paramref name="index"/>.</summary>
    public async Task<IReadOnlyList<DetectionLog>> GetMf1DetectionLogAsync(int index, CancellationToken ct = default)
    {
        var data = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)index);
        var f = await conn.SendExpectAsync(Command.Mf1GetDetectionLog, Status.Success, data, ct: ct);

        var logs = new List<DetectionLog>();
        const int entry = 18; // block + bitfield + uid(4) + nt(4) + nr(4) + ar(4)
        for (var o = 0; o + entry <= f.Data.Length; o += entry)
        {
            var block = f.Data[o];
            var bits = f.Data[o + 1];
            logs.Add(new DetectionLog(
                Block: block,
                KeyType: (bits & 0x01) == 0 ? MfKeyType.A : MfKeyType.B,
                IsNested: (bits & 0x02) != 0,
                Uid: f.Data[(o + 2)..(o + 6)],
                Nt: f.Data[(o + 6)..(o + 10)],
                Nr: f.Data[(o + 10)..(o + 14)],
                Ar: f.Data[(o + 14)..(o + 18)]));
        }
        return logs;
    }

    /// <summary>Reads all captured nonce records.</summary>
    public async Task<IReadOnlyList<DetectionLog>> GetAllMf1DetectionLogsAsync(CancellationToken ct = default)
    {
        var count = await GetMf1DetectionCountAsync(ct);
        var all = new List<DetectionLog>();
        while (all.Count < count)
        {
            var batch = await GetMf1DetectionLogAsync(all.Count, ct);
            if (batch.Count == 0) break;
            all.AddRange(batch);
        }
        return all;
    }

    public async Task<bool> GetMf1FieldOffDoResetAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1GetFieldOffDoReset, Status.Success, ct: ct);
        return f.Data.Length > 0 && f.Data[0] != 0;
    }

    public Task SetMf1FieldOffDoResetAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetFieldOffDoReset, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public async Task<Mf1PrngConfig> GetMf1PrngConfigAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1GetPrngType, Status.Success, ct: ct);
        if (f.Data.Length == 0 || !Enum.IsDefined((MifareClassicPrngType)f.Data[0]))
            throw new ChameleonException(Strings.Device_NoPrng, f.Status);
        return new((MifareClassicPrngType)f.Data[0],
            f.Data.Length >= 5 ? BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(1, 4)) : null);
    }

    public async Task<MifareClassicPrngType> GetMf1PrngTypeAsync(CancellationToken ct = default) =>
        (await GetMf1PrngConfigAsync(ct)).Type;

    public Task SetMf1PrngTypeAsync(MifareClassicPrngType prng, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf1SetPrngType, Status.Success, [(byte)prng], ct: ct);

    public async Task SetMf1PrngConfigAsync(MifareClassicPrngType prng, uint? staticNonce, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(prng)) throw new ArgumentOutOfRangeException(nameof(prng));
        if (staticNonce is null)
        {
            await SetMf1PrngTypeAsync(prng, ct);
            return;
        }
        var current = await GetMf1PrngConfigAsync(ct);
        if (current.StaticNonce is null)
        {
            if (staticNonce != Mf1PrngConfig.DefaultStaticNonce)
                throw new NotSupportedException(Strings.Slots_StaticNonceFirmwareRequired);
            await SetMf1PrngTypeAsync(prng, ct);
            return;
        }
        var data = new byte[5];
        data[0] = (byte)prng;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(1), staticNonce.Value);
        await conn.SendExpectAsync(Command.Mf1SetPrngType, Status.Success, data, ct: ct);
    }

    // ---- MIFARE Classic key-recovery acquisition (reader side) --------
    // These talk to the card on the reader to collect the material the darkside / nested
    // attacks need; the solving is done in software (ChameLab.Services.*Recovery).

    /// <summary>
    /// Detects the card's nonce PRNG level: Static, Weak (nested) or Hard (hardnested).
    /// Requires an ISO14443-A tag on the reader.
    /// </summary>
    public async Task<MifareClassicPrngType> DetectNtLevelAsync(CancellationToken ct = default)
    {
        var f = await conn.SendAsync(Command.Mf1DetectPrng, ct: ct);
        if (f.Status != Status.HfTagOk || f.Data.Length == 0)
            throw new ChameleonException(Strings.Device_NoPrng, f.Status);
        return (MifareClassicPrngType)f.Data[0]; // 0 static, 1 weak, 2 hard
    }

    /// <summary>
    /// Measures the PRNG distance between the known key's nonce and the target, needed to seed
    /// the nested attack's nonce sweep. <paramref name="key"/> is a working 6-byte sector key.
    /// </summary>
    public Task<NtDistance> GetNtDistanceAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct = default) =>
        GetNtDistanceAsync(block, keyType.ToWire(), key, ct);

    internal async Task<NtDistance> GetNtDistanceAsync(int block, byte keyTypeWire, byte[] key, CancellationToken ct = default)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.");
        var data = new byte[8];
        data[0] = keyTypeWire;
        data[1] = (byte)block;
        key.CopyTo(data, 2);
        // Finish the firmware reply before a skipped sector can start another measurement.
        ct.ThrowIfCancellationRequested();
        var f = await conn.SendAsync(Command.Mf1DetectNtDist, data, timeoutMs: 10000);
        ct.ThrowIfCancellationRequested();
        if (f.Status != Status.HfTagOk || f.Data.Length < 8)
            throw new ChameleonException(Strings.Device_NoDistance, f.Status);
        return new NtDistance(
            BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(0, 4)),
            BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(4, 4)));
    }

    /// <summary>
    /// Collects nested-attack nonce samples for <paramref name="targetBlock"/>/<paramref name="targetKeyType"/>,
    /// authenticating through the known key on <paramref name="block"/>. <paramref name="isStatic"/>
    /// selects the static-nonce variant (records carry no parity then).
    /// </summary>
    public Task<IReadOnlyList<NestedNonce>> GetNestedNoncesAsync(
        int block, MfKeyType keyType, byte[] key, int targetBlock, MfKeyType targetKeyType,
        bool isStatic = false, CancellationToken ct = default) =>
        isStatic
            ? GetStaticNestedNoncesOnlyAsync(block, keyType, key, targetBlock, targetKeyType, ct)
            : GetNestedNoncesAsync(block, keyType.ToWire(), key, targetBlock, targetKeyType, ct);

    private async Task<IReadOnlyList<NestedNonce>> GetStaticNestedNoncesOnlyAsync(
        int block, MfKeyType keyType, byte[] key, int targetBlock, MfKeyType targetKeyType, CancellationToken ct) =>
        (await GetStaticNestedNoncesAsync(block, keyType, key, targetBlock, targetKeyType, ct)).Nonces;

    internal async Task<IReadOnlyList<NestedNonce>> GetNestedNoncesAsync(
        int block, byte keyTypeWire, byte[] key, int targetBlock, MfKeyType targetKeyType,
        CancellationToken ct = default)
    {
        var f = await AcquireNestedAsync(block, keyTypeWire, key, targetBlock, targetKeyType, false, ct);
        if (f.Data.Length < 18 || f.Data.Length % 9 != 0)
            throw new ChameleonException(Strings.Device_IncompleteNested, f.Status);
        var nonces = new List<NestedNonce>();
        for (var i = 0; i < f.Data.Length; i += 9)
            nonces.Add(new NestedNonce(
                BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(i, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(i + 4, 4)), f.Data[i + 8]));
        return nonces;
    }

    /// <summary>Static-nested captures include the authentication UID chosen by the firmware's cascade handling.</summary>
    public async Task<(uint Uid, IReadOnlyList<NestedNonce> Nonces)> GetStaticNestedNoncesAsync(
        int block, MfKeyType keyType, byte[] key, int targetBlock, MfKeyType targetKeyType, CancellationToken ct = default)
    {
        var f = await AcquireNestedAsync(block, keyType.ToWire(), key, targetBlock, targetKeyType, true, ct);
        if (f.Data.Length < 20 || (f.Data.Length - 4) % 8 != 0)
            throw new ChameleonException(Strings.Device_IncompleteStaticNested, f.Status);
        var uid = BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(0, 4));
        var nonces = new List<NestedNonce>();
        for (var i = 4; i < f.Data.Length; i += 8)
            nonces.Add(new NestedNonce(
                BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(i, 4)),
                BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(i + 4, 4)), 0));
        return (uid, nonces);
    }

    /// <summary>Collects A/B static encrypted nonces through a backdoor key, including optional hidden sector 32.</summary>
    public async Task<(uint Uid, IReadOnlyList<(NestedNonce A, NestedNonce B)> Sectors)> GetStaticEncryptedNestedNoncesAsync(
        byte[] backdoorKey, int sectorCount, CancellationToken ct = default, int startingSector = 0)
    {
        if (backdoorKey.Length != 6) throw new ArgumentException("Key must be 6 bytes.", nameof(backdoorKey));
        if (sectorCount is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(sectorCount));
        if (startingSector < 0 || startingSector >= sectorCount) throw new ArgumentOutOfRangeException(nameof(startingSector));
        var data = new byte[8];
        backdoorKey.CopyTo(data, 0);
        data[6] = (byte)sectorCount;
        data[7] = (byte)startingSector;
        // Drain the device reply before honoring cancellation; collection can take 30 seconds.
        ct.ThrowIfCancellationRequested();
        var frame = await conn.SendExpectAsync(Command.Mf1EncNestedAcquire, Status.HfTagOk, data, timeoutMs: 30000);
        ct.ThrowIfCancellationRequested();
        return ParseStaticEncryptedCapture(frame, sectorCount - startingSector);
    }

    /// <summary>Collect SEN evidence using a normal authenticated sector key (firmware command 2900).</summary>
    public async Task<(uint Uid, IReadOnlyList<(NestedNonce A, NestedNonce B)> Sectors)> GetStaticEncryptedNestedNoncesWithKeyAsync(
        byte[] key, int knownBlock, MfKeyType knownType, int sectorCount, CancellationToken ct = default)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.", nameof(key));
        if (knownBlock is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(knownBlock));
        if (sectorCount is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(sectorCount));
        if (knownType is not (MfKeyType.A or MfKeyType.B)) throw new ArgumentOutOfRangeException(nameof(knownType));
        var data = new byte[10];
        key.CopyTo(data, 0);
        data[6] = (byte)sectorCount;
        data[8] = (byte)knownBlock;
        data[9] = knownType.ToWire();
        ct.ThrowIfCancellationRequested();
        var frame = await SendChameLabExpectAsync(Command.Mf1EncNestedWithKey, Status.HfTagOk, data, timeoutMs: 30000);
        ct.ThrowIfCancellationRequested();
        return ParseStaticEncryptedCapture(frame, sectorCount);
    }

    private static (uint Uid, IReadOnlyList<(NestedNonce A, NestedNonce B)> Sectors) ParseStaticEncryptedCapture(ChameleonFrame frame, int sectorCount)
    {
        if (frame.Data.Length != 4 + 14 * sectorCount)
            throw new ChameleonException(Strings.Device_IncompleteStaticEnc, frame.Status);
        NestedNonce Read(int offset)
        {
            var half = BinaryPrimitives.ReadUInt16BigEndian(frame.Data.AsSpan(offset, 2));
            var nt = ((uint)half << 16) | Crypto.Crypto1.PrngSuccessor(half, 16);
            return new NestedNonce(nt, BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(offset + 3, 4)),
                (byte)(frame.Data[offset + 2] & 15));
        }
        var sectors = new List<(NestedNonce A, NestedNonce B)>();
        for (var i = 4; i < frame.Data.Length; i += 14) sectors.Add((Read(i), Read(i + 7)));
        return (BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(0, 4)), sectors);
    }

    public async Task<byte[]?> CheckMifareKeysOnBlockAsync(int block, MfKeyType type,
        IReadOnlyList<byte[]> keys, CancellationToken ct = default,
        MifareRecoverySession? session = null, Action<byte[]>? onFound = null)
    {
        if (block is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(block));
        if (type is not (MfKeyType.A or MfKeyType.B)) throw new ArgumentOutOfRangeException(nameof(type));
        if (keys.Count is < 1 or > 83) throw new ArgumentOutOfRangeException(nameof(keys));
        if (keys.Any(key => key.Length != 6)) throw new ArgumentException("Key must be 6 bytes.", nameof(keys));
        if (keys.Count > MifareKeyCheckBatchLimit)
        {
            foreach (var chunk in keys.Chunk(MifareKeyCheckBatchLimit))
                if (await CheckMifareKeysOnBlockAsync(block, type, chunk, ct, session, onFound) is { } hit)
                    return hit;
            return null;
        }
        var data = new byte[3 + keys.Count * 6];
        data[0] = (byte)block; data[1] = type.ToWire(); data[2] = (byte)keys.Count;
        for (var i = 0; i < keys.Count; i++)
        {
            keys[i].CopyTo(data, 3 + 6 * i);
        }
        ct.ThrowIfCancellationRequested();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var frame = await conn.SendAsync(Command.Mf1CheckKeysOnBlock, data, timeoutMs: 10000);
        if (frame.Status == Status.MfErrAuth)
        {
            foreach (var key in keys) session?.Rejected.Add((block, type, MifareRecoverySession.Value(key)));
            session?.RecordCandidates(System.Diagnostics.Stopwatch.GetElapsedTime(started), keys.Count);
            ct.ThrowIfCancellationRequested();
            return null;
        }
        if (frame.Status != Status.HfTagOk || frame.Data.Length != 7 || frame.Data[0] > 1)
            throw new ChameleonException(Strings.Device_CouldNotCheckCandidates, frame.Status);
        if (frame.Data[0] == 0)
        {
            foreach (var key in keys) session?.Rejected.Add((block, type, MifareRecoverySession.Value(key)));
            session?.RecordCandidates(System.Diagnostics.Stopwatch.GetElapsedTime(started), keys.Count);
            ct.ThrowIfCancellationRequested();
            return null;
        }
        var found = frame.Data[1..7];
        if (!keys.Any(key => key.AsSpan().SequenceEqual(found)))
            throw new ChameleonException(Strings.Device_UnexpectedCandidate, frame.Status);
        var tested = 0;
        foreach (var key in keys)
        {
            tested++;
            if (key.AsSpan().SequenceEqual(found)) break;
            session?.Rejected.Add((block, type, MifareRecoverySession.Value(key)));
        }
        session?.RecordCandidates(System.Diagnostics.Stopwatch.GetElapsedTime(started), tested);
        onFound?.Invoke(found);
        ct.ThrowIfCancellationRequested();
        return found;
    }

    /// <summary>The firmware's batch key check (<see cref="Command.Mf1CheckKeysOfSectors"/>) takes
    /// at most this many keys in one command.</summary>
    public const int BatchKeyCheckMaxKeys = 83;

    // One check is one candidate against one sector/key type, not one key across the card.
    internal int MifareKeyCheckBatchLimit => conn.Transport.Kind == TransportKind.Ble ? 32 : 8;
    private const int BatchKeyCheckChunkTimeoutMs = 30_000;

    /// <summary>Whether the connected firmware advertises the batch key check command.</summary>
    public async Task<bool> SupportsBatchKeyCheckAsync(CancellationToken ct = default) =>
        (await GetCapabilitiesAsync(ct)).Contains((ushort)Command.Mf1CheckKeysOfSectors);

    /// <summary>
    /// Checks a dictionary against several sectors in one firmware pass
    /// (<see cref="Command.Mf1CheckKeysOfSectors"/>): the device tries every key on each requested
    /// (sector, key type) and, when key A opens a sector, lifts key B straight from the trailer.
    /// Far fewer host round-trips than one authentication per key, which matters most over BLE.
    /// <paramref name="wanted"/> lists the pairs still missing a key (sectors 0..39); the result maps
    /// the pairs that were opened to the key that opened them - it may include a key B the trailer
    /// revealed even when only A was asked for. Each request contains at most 8 checks over USB/TCP
    /// or 32 over BLE: requested sector/key pairs times candidate keys. Pairs retain the supplied order.
    /// <paramref name="keysChecked"/> advances only after a candidate chunk has covered every pending pair.
    /// <paramref name="onChecking"/> identifies the pairs in the request about to be sent and the completed key count.
    /// Partial results are delivered through onFound even if the card leaves or the call is canceled.
    /// With stopAfterFirstKey, all keys from the successful reply are retained before returning;
    /// no further dictionary chunk is sent.
    /// Card loss interrupts the scan; an unfinished chunk is never reported as fully checked. Throws
    /// <see cref="NotSupportedException"/> on firmware without the command.
    /// </summary>
    public async Task<IReadOnlyDictionary<(int Sector, MfKeyType Type), byte[]>> CheckMifareKeysOfSectorsAsync(
        IReadOnlyCollection<(int Sector, MfKeyType Type)> wanted,
        IReadOnlyList<byte[]> keys,
        IProgress<int>? keysChecked = null,
        Action<(int Sector, MfKeyType Type), byte[]>? onFound = null,
        CancellationToken ct = default, bool stopAfterFirstKey = false,
        MifareRecoverySession? session = null, MifareSectorControl? sectorControl = null,
        Action<IReadOnlyList<(int Sector, MfKeyType Type)>, int>? onChecking = null)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(keys);
        if (!await SupportsBatchKeyCheckAsync(ct))
            throw new NotSupportedException(Strings.Device_NoBatchKeyCheck);

        var result = new Dictionary<(int, MfKeyType), byte[]>();
        var dictionary = keys.Where(k => k.Length == 6).DistinctBy(Convert.ToHexString).ToArray();
        var pairs = wanted.Where(w => w.Sector is >= 0 and < 40).Distinct().ToArray();
        if (dictionary.Length == 0 || pairs.Length == 0) return result;

        // Bit layout the firmware uses for both the request mask and the found mask: sector * 2 + key
        // type (A = 0, B = 1), MSB first within byte index/8. A set request bit means "skip this pair".
        static int BitOf((int Sector, MfKeyType Type) p) => p.Sector * 2 + (p.Type == MfKeyType.A ? 0 : 1);

        var checkedKeys = 0;
        while (checkedKeys < dictionary.Length)
        {
            ct.ThrowIfCancellationRequested();
            var rawPending = pairs.Where(p => !result.ContainsKey(p));
            var pending = (sectorControl is null ? rawPending : sectorControl.OrderPairs(rawPending)).ToList();
            if (pending.Count == 0) break;
            var keyCount = Math.Max(1, MifareKeyCheckBatchLimit / Math.Min(pending.Count, MifareKeyCheckBatchLimit));
            var chunk = dictionary.Skip(checkedKeys).Take(keyCount).ToArray();
            var pairLimit = MifareKeyCheckBatchLimit / chunk.Length;
            var next = 0;
            while (next < pending.Count)
            {
                ct.ThrowIfCancellationRequested();
                var attempted = new List<(int Sector, MfKeyType Type)>();
                while (next < pending.Count)
                {
                    var pair = pending[next];
                    if (result.ContainsKey(pair)) { next++; continue; }
                    // Firmware walks the mask in ascending order. End the request before a wrap/shuffle.
                    if (attempted.Count > 0 && (attempted.Count == pairLimit || BitOf(pair) < BitOf(attempted[^1]))) break;
                    attempted.Add(pair);
                    next++;
                }
                if (attempted.Count == 0) continue;
                var attemptedPairs = attempted.ToArray();
                using var sectorScope = sectorControl?.Watch(attemptedPairs[0].Sector);
                var mask = new byte[10];
                Array.Fill(mask, (byte)0xFF);
                foreach (var pair in attemptedPairs)
                {
                    var bit = BitOf(pair);
                    mask[bit / 8] &= (byte)~(0x80 >> (bit % 8));
                }
                var payload = new byte[10 + chunk.Length * 6];
                mask.CopyTo(payload, 0);
                for (var i = 0; i < chunk.Length; i++) chunk[i].CopyTo(payload, 10 + i * 6);

                // The firmware cannot cancel a command. Drain its reply before allowing another
                // command to start, and save any found keys before honoring cancellation.
                onChecking?.Invoke(attemptedPairs, checkedKeys);
                ct.ThrowIfCancellationRequested();
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var frame = await conn.SendAsync(Command.Mf1CheckKeysOfSectors, payload, timeoutMs: BatchKeyCheckChunkTimeoutMs);

                // The card leaving the field (HfTagNo) still returns the keys found before it went.
                if (frame.Data.Length != 490 || frame.Status is not (Status.HfTagOk or Status.HfTagNo
                    or Status.HfErrStat or Status.HfErrCrc or Status.HfCollision or Status.HfErrBcc or Status.HfErrParity or Status.HfErrAts))
                    throw new ChameleonException(Strings.Device_CouldNotCheckCandidates, frame.Status);

                var returnedPairs = attemptedPairs.Concat(attemptedPairs.Where(p => p.Type == MfKeyType.A)
                    .Select(p => (p.Sector, Type: MfKeyType.B))).Distinct();
                foreach (var pair in returnedPairs)
                {
                    if (result.ContainsKey(pair)) continue;
                    var bit = BitOf(pair);
                    if ((frame.Data[bit / 8] & (0x80 >> (bit % 8))) == 0) continue;
                    var key = frame.Data[(10 + 6 * bit)..(16 + 6 * bit)];
                    result[pair] = key;
                    onFound?.Invoke(pair, key); // report as the chunk finds it, not only at the end
                }

                ct.ThrowIfCancellationRequested();
                // HfTagNo aborts the firmware loop midway, so this chunk was not fully checked.
                // Keep the found keys, but do not report an exhausted dictionary to the caller.
                if (frame.Status != Status.HfTagOk)
                    throw new ChameleonException(Strings.Device_CouldNotCheckCandidates, frame.Status);

                if (session is not null)
                {
                    session.RecordAuthentication(System.Diagnostics.Stopwatch.GetElapsedTime(started), attemptedPairs.Length * chunk.Length);
                    foreach (var p in attemptedPairs)
                        foreach (var candidate in chunk)
                        {
                            if (result.TryGetValue(p, out var found))
                            {
                                if (found.AsSpan().SequenceEqual(candidate)) break;
                                // A readable trailer B may not be one of the submitted keys.
                                if (!chunk.Any(k => k.AsSpan().SequenceEqual(found))) break;
                            }
                            session.Rejected.Add((MifareClassic.SectorTrailerBlock(p.Sector), p.Type, MifareRecoverySession.Value(candidate)));
                        }
                }
                if (stopAfterFirstKey && result.Count > 0) return result;
                if (sectorScope?.Canceled == true && next < pending.Count)
                {
                    var skippedSector = attemptedPairs[0].Sector;
                    var deferred = new List<(int Sector, MfKeyType Type)>();
                    for (var i = next; i < pending.Count;)
                    {
                        if (pending[i].Sector == skippedSector)
                        {
                            deferred.Add(pending[i]);
                            pending.RemoveAt(i);
                        }
                        else i++;
                    }
                    pending.AddRange(deferred);
                }
            }
            checkedKeys += chunk.Length;
            keysChecked?.Report(checkedKeys);
        }

        return result;
    }

    private async Task<ChameleonFrame> AcquireNestedAsync(
        int block, byte keyTypeWire, byte[] key, int targetBlock, MfKeyType targetKeyType,
        bool isStatic, CancellationToken ct)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.");
        var data = new byte[10];
        data[0] = keyTypeWire;
        data[1] = (byte)block;
        key.CopyTo(data, 2);
        data[8] = targetKeyType.ToWire();
        data[9] = (byte)targetBlock;
        var cmd = isStatic ? Command.Mf1StaticNestedAcquire : Command.Mf1NestedAcquire;
        // Firmware cannot interrupt acquisition; keep a late reply out of the next sector.
        ct.ThrowIfCancellationRequested();
        var f = await conn.SendAsync(cmd, data, timeoutMs: 30000);
        ct.ThrowIfCancellationRequested();
        if (f.Status != Status.HfTagOk)
            throw new ChameleonException(Strings.Device_CouldNotCollectNested, f.Status);
        return f;
    }

    /// <summary>Probes whether a target key is vulnerable to darkside (defaults to sector 0, key B).</summary>
    public async Task<IReadOnlyList<HardnestedSample>> GetHardnestedNoncesAsync(
        bool slow, int knownBlock, MfKeyType knownType, byte[] knownKey,
        int targetBlock, MfKeyType targetType, CancellationToken ct = default)
    {
        if (knownBlock is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(knownBlock));
        if (targetBlock is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(targetBlock));
        if (knownKey.Length != 6) throw new ArgumentException("Key must be 6 bytes.", nameof(knownKey));
        var data = new byte[11];
        data[0] = slow ? (byte)1 : (byte)0;
        data[1] = (byte)knownType;
        data[2] = (byte)knownBlock;
        knownKey.CopyTo(data, 3);
        data[9] = (byte)targetType;
        data[10] = (byte)targetBlock;
        ct.ThrowIfCancellationRequested();
        var frame = await conn.SendExpectAsync(Command.Mf1HardnestedAcquire, Status.HfTagOk,
            data, timeoutMs: 30000);
        ct.ThrowIfCancellationRequested();
        if (frame.Data.Length == 0 || frame.Data.Length % 9 != 0)
            throw new ChameleonException(Strings.Device_InvalidHardnested, frame.Status);
        var samples = new List<HardnestedSample>(frame.Data.Length / 9 * 2);
        for (var offset = 0; offset < frame.Data.Length; offset += 9)
        {
            var parity = frame.Data[offset + 8];
            samples.Add(new HardnestedSample(
                BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(offset, 4)), (byte)(parity >> 4)));
            samples.Add(new HardnestedSample(
                BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(offset + 4, 4)), (byte)(parity & 15)));
        }
        return samples;
    }

    public async Task<DarksideResult> CheckDarksideAsync(CancellationToken ct = default, int block = 3, MfKeyType keyType = MfKeyType.B)
    {
        var f = await CollectDarksideAsync([(byte)keyType, (byte)block, 1, 15], ct);
        if (f.Status != Status.HfTagOk || f.Data.Length == 0) return DarksideResult.Fixed;
        var status = f.Data[0];
        return status <= 4 ? (DarksideResult)status : DarksideResult.Fixed;
    }

    /// <summary>
    /// Collects one darkside round for <paramref name="targetBlock"/>/<paramref name="targetKeyType"/>,
    /// returning the firmware status and, when <see cref="DarksideResult.Vulnerable"/>, the captured data.
    /// </summary>
    public async Task<DarksideCapture> TryGetDarksideAsync(
        int targetBlock, MfKeyType targetKeyType, bool firstRecover, int syncMax, CancellationToken ct = default)
    {
        var data = new byte[] { targetKeyType.ToWire(), (byte)targetBlock, (byte)(firstRecover ? 1 : 0), (byte)syncMax };
        var f = await CollectDarksideAsync(data, ct);
        if (f.Status != Status.HfTagOk)
            throw new ChameleonException(Strings.Device_NotDarkside, f.Status);
        if (f.Data.Length == 0)
            return new(DarksideResult.Fixed);
        var status = f.Data[0] <= 4 ? (DarksideResult)f.Data[0] : DarksideResult.Fixed;
        if (status != DarksideResult.Vulnerable)
            return new(status);
        if (f.Data.Length != 33)
            throw new ChameleonException(Strings.Device_NotDarkside, f.Status);

        var d = f.Data.AsSpan(1);
        var uid = BinaryPrimitives.ReadUInt32BigEndian(d[..4]);
        var nt1 = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(4, 4));
        var par = BinaryPrimitives.ReadUInt64BigEndian(d.Slice(8, 8));
        var ks1 = BinaryPrimitives.ReadUInt64BigEndian(d.Slice(16, 8));
        var nr = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(24, 4));
        var ar = BinaryPrimitives.ReadUInt32BigEndian(d.Slice(28, 4));
        return new(DarksideResult.Vulnerable, uid, new DarksideItem(nt1, ks1, par, nr, ar));
    }

    /// <summary>
    /// Collects one darkside round for <paramref name="targetBlock"/>/<paramref name="targetKeyType"/>.
    /// Throws when the card is no longer vulnerable; <paramref name="firstRecover"/> is false on
    /// retries that gather another round for the parity-zero case.
    /// </summary>
    public async Task<(uint Uid, DarksideItem Item)> GetDarksideAsync(
        int targetBlock, MfKeyType targetKeyType, bool firstRecover, int syncMax, CancellationToken ct = default)
    {
        var capture = await TryGetDarksideAsync(targetBlock, targetKeyType, firstRecover, syncMax, ct);
        if (capture.Status != DarksideResult.Vulnerable || capture.Item is null)
            throw new ChameleonException(Strings.Device_NotDarkside, Status.HfTagOk);
        return (capture.Uid, capture.Item);
    }

    private async Task<ChameleonFrame> CollectDarksideAsync(byte[] data, CancellationToken ct)
    {
        // The firmware cannot cancel a parity sweep. Keep its reply attached to
        // this request before allowing another command (including another Darkside).
        // Firmware 2.3.18 bounds the sweep at 90s; allow RF/relay overhead here.
        ct.ThrowIfCancellationRequested();
        var frame = await conn.SendAsync(Command.Mf1DarksideAcquire, data, timeoutMs: 120000);
        ct.ThrowIfCancellationRequested();
        return frame;
    }

    // ---- Ultralight / NTAG emulator settings --------------------------

    public async Task<bool> GetMf0UidMagicModeAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf0NtagGetUidMagicMode, Status.Success, ct: ct);
        return f.Data.Length > 0 && f.Data[0] != 0;
    }

    public Task SetMf0UidMagicModeAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf0NtagSetUidMagicMode, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public async Task<EmulatorWriteMode> GetMf0WriteModeAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf0NtagGetWriteMode, Status.Success, ct: ct);
        return (EmulatorWriteMode)(f.Data.Length > 0 ? f.Data[0] : 0);
    }

    public Task SetMf0WriteModeAsync(EmulatorWriteMode mode, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf0NtagSetWriteMode, Status.Success, [(byte)mode], ct: ct);

    public async Task<bool> GetMf0DetectionEnableAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf0NtagGetDetectionEnable, Status.Success, ct: ct);
        return f.Data.Length > 0 && f.Data[0] != 0;
    }

    public Task SetMf0DetectionEnableAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf0NtagSetDetectionEnable, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    /// <summary>Reads the captured Ultralight / NTAG passwords without resetting collection.</summary>
    public async Task<IReadOnlyList<byte[]>> GetAllMf0DetectionPasswordsAsync(CancellationToken ct = default)
    {
        var countFrame = await conn.SendExpectAsync(Command.Mf0NtagGetDetectionCount, Status.Success, ct: ct);
        if (countFrame.Data.Length != 4) throw new System.IO.InvalidDataException(Strings.Device_IncompleteResponse);
        var count = checked((int)BinaryPrimitives.ReadUInt32BigEndian(countFrame.Data));
        var passwords = new List<byte[]>();
        while (passwords.Count < count)
        {
            var index = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(index, (uint)passwords.Count);
            var frame = await conn.SendExpectAsync(Command.Mf0NtagGetDetectionLog, Status.Success, index, ct: ct);
            if (frame.Data.Length == 0 || frame.Data.Length % 4 != 0)
                throw new System.IO.InvalidDataException(Strings.Device_IncompleteResponse);
            for (var offset = 0; offset < frame.Data.Length && passwords.Count < count; offset += 4)
                passwords.Add(frame.Data[offset..(offset + 4)]);
        }
        return passwords;
    }

    // ---- Scanning ------------------------------------------------------

    public async Task<IReadOnlyList<Hf14aTag>> Hf14aScanAsync(CancellationToken ct = default)
    {
        var f = await conn.SendAsync(Command.Hf14aScan, timeoutMs: 4000, ct: ct);
        if (f.Status != Status.HfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_NoHfTag, f.Status.Describe()), f.Status);
        var tags = new List<Hf14aTag>();
        var o = 0;
        var d = f.Data;
        while (o < d.Length)
        {
            int uidLen = d[o++];
            if (o + uidLen + 4 > d.Length) break;
            var uid = d[o..(o + uidLen)]; o += uidLen;
            var atqa = d[o..(o + 2)]; o += 2;
            var sak = d[o++];
            int atsLen = d[o++];
            var ats = (atsLen > 0 && o + atsLen <= d.Length) ? d[o..(o + atsLen)] : [];
            o += atsLen;
            tags.Add(new Hf14aTag(uid, atqa, sak, ats));
        }
        return tags;
    }

    /// <summary>
    /// Records ISO14443-A traffic for <paramref name="timeoutMs"/> while the Chameleon answers a reader as the
    /// card in its active slot: the reader's frames and its own answers, packed as <c>[bits:be16][bytes…]</c>
    /// (bit 15 set for its answers). Requests v1 hardware timing; older firmware returns legacy frames.
    /// Decode either format with <see cref="Models.HfSniff.ParseChameleon"/>.
    /// Needs emulator (tag) mode; an empty array when no reader spoke.
    /// </summary>
    public async Task<byte[]> Hf14aSniffAsync(int timeoutMs = 5000, CancellationToken ct = default)
    {
        timeoutMs = Math.Clamp(timeoutMs, 1, 30000);
        var f = await conn.SendAsync(Command.Hf14aSniff, [(byte)(timeoutMs >> 8), (byte)timeoutMs, 1],
            timeoutMs: timeoutMs + 5000, ct: ct);
        if (f.Status == Status.ParErr)
            f = await conn.SendAsync(Command.Hf14aSniff, [(byte)(timeoutMs >> 8), (byte)timeoutMs],
                timeoutMs: timeoutMs + 5000, ct: ct);
        return f.Status switch
        {
            Status.Success or Status.HfTagOk => f.Data,
            Status.HfTagNo => [],
            _ => throw new ChameleonException(string.Format(Strings.Device_HfSniffFailed, f.Status.Describe()), f.Status),
        };
    }

    public async Task<Em410xTag> Em410xScanAsync(CancellationToken ct = default)
    {
        var f = await conn.SendAsync(Command.Em410xScan, timeoutMs: 4000, ct: ct);
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_NoEm410x, f.Status.Describe()), f.Status);
        var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(f.Data);
        var idLen = type == TagSpecificType.Em410xElectra ? 13 : 5;
        var id = f.Data.Length >= 2 + idLen ? f.Data[2..(2 + idLen)] : f.Data[2..];
        return new Em410xTag(type, id);
    }

    public const int LfSniffMaxSamples = 32768;
    private const int LfSniffChunkSize = 4000;

    /// <summary>
    /// Turns the 125 kHz field on and records the antenna envelope, one 8-bit ADC sample per carrier
    /// cycle (8 µs). Newer firmware captures up to <see cref="LfSniffMaxSamples"/> (32 768 samples,
    /// ~262 ms) and returns it in chunks; older firmware caps at 4000 samples (32 ms).
    /// Returns an empty array when nothing was captured. Needs reader mode.
    /// </summary>
    public async Task<byte[]> LfSniffAsync(int timeoutMs = 2000, CancellationToken ct = default,
        int maxSamples = LfSniffMaxSamples)
    {
        byte[] result = [];
        await conn.RunExclusiveAsync(async () => result = await LfSniffCoreAsync(timeoutMs, ct, maxSamples), ct);
        return result;
    }

    private async Task<byte[]> LfSniffCoreAsync(int timeoutMs, CancellationToken ct, int maxSamples)
    {
        timeoutMs = Math.Clamp(timeoutMs, 1, 10000);
        maxSamples = Math.Clamp(maxSamples, 1, LfSniffMaxSamples);
        var chunkCmd = await ResolveSupportedChameLabCommandAsync(Command.LfSniffChunk, ct);
        var chunked = chunkCmd is not null;
        var request = chunked
            ? new byte[] { (byte)(timeoutMs >> 8), (byte)timeoutMs, (byte)(maxSamples >> 8), (byte)maxSamples }
            : [(byte)(timeoutMs >> 8), (byte)timeoutMs];
        var f = await conn.SendAsync(Command.LfSniff, request, timeoutMs: timeoutMs + 3000, ct: ct);
        if (f.Status == Status.LfTagNoFound) return [];
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_LfSniffFailed, f.Status.Describe()), f.Status);
        if (!chunked) return f.Data;
        if (f.Data.Length != 8) throw new InvalidOperationException(Strings.Tools_LabInvalidCapture);
        var captureId = BinaryPrimitives.ReadUInt32BigEndian(f.Data);
        var total = BinaryPrimitives.ReadUInt32BigEndian(f.Data.AsSpan(4));
        if (captureId == 0 || total == 0 || total > maxSamples)
            throw new InvalidOperationException(Strings.Tools_LabInvalidCapture);
        var samples = new byte[(int)total];
        for (var offset = 0; offset < samples.Length;)
        {
            var count = Math.Min(LfSniffChunkSize, samples.Length - offset);
            var req = new byte[10];
            BinaryPrimitives.WriteUInt32BigEndian(req, captureId);
            BinaryPrimitives.WriteUInt32BigEndian(req.AsSpan(4), (uint)offset);
            BinaryPrimitives.WriteUInt16BigEndian(req.AsSpan(8), (ushort)count);
            var chunk = await conn.SendExpectAsync(chunkCmd!.Value, Status.Success, req, timeoutMs: 3000, ct: ct);
            if (chunk.Data.Length != count) throw new InvalidOperationException(Strings.Tools_LabInvalidCapture);
            chunk.Data.CopyTo(samples, offset);
            offset += count;
        }
        return samples;
    }

    /// <summary>
    /// Scans one of the non-EM LF protocols. The returned <see cref="LfScanResult.Id"/>
    /// is the raw emulator-ID buffer the firmware reports, so it can be written
    /// straight back with <see cref="SetLfEmulatorIdAsync"/>.
    /// </summary>
    public Task<LfScanResult> LfScanAsync(TagSpecificType type, CancellationToken ct = default) =>
        LfScanAsync(type, 0, ct);

    /// <summary>
    /// Scans one of the non-EM LF protocols, passing a protocol-specific format hint when applicable
    /// (for HID Prox, a Wiegand format ID; 0 = auto-detect). The returned <see cref="LfScanResult.Id"/>
    /// is the raw emulator-ID buffer the firmware reports, so it can be written
    /// straight back with <see cref="SetLfEmulatorIdAsync"/>.
    /// </summary>
    public async Task<LfScanResult> LfScanAsync(TagSpecificType type, byte formatHint, CancellationToken ct = default)
    {
        var (cmd, data) = type switch
        {
            TagSpecificType.HidProx => (Command.HidProxScan, [formatHint]),
            TagSpecificType.IoProx => (Command.IoProxScan, []),
            TagSpecificType.Viking => (Command.VikingScan, []),
            TagSpecificType.Pac => (Command.PacScan, []),
            TagSpecificType.Jablotron => (Command.JablotronScan, []),
            TagSpecificType.FarpointePyramid => (Command.PyramidScan, Array.Empty<byte>()),
            TagSpecificType.Paradox => (Command.LfAutoScan, new byte[] { 0, (byte)TagSpecificType.Paradox }),
            TagSpecificType.Idteck => (Command.IdteckScan, Array.Empty<byte>()),
            TagSpecificType.Indala => (Command.Indala, [0]),
            _ => throw new NotSupportedException(string.Format(Strings.Device_LfScanUnsupported, type.DisplayName())),
        };

        var f = await SendChameLabAsync(cmd, data, timeoutMs: 4000, ct: ct);
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, type.DisplayName(), f.Status.Describe()), f.Status);

        var len = type.LfIdLength();
        if (type == TagSpecificType.Paradox)
        {
            if (f.Data.Length != len + 2 || BinaryPrimitives.ReadUInt16BigEndian(f.Data) != (ushort)type)
                throw new ChameleonException(string.Format(Strings.Device_NoTagOfType, type.DisplayName(), Status.LfTagNoFound.Describe()), Status.LfTagNoFound);
            return new LfScanResult(type, f.Data[2..]);
        }
        return new LfScanResult(type, f.Data[..Math.Min(len, f.Data.Length)]);
    }

    internal async Task RequireParadoxReaderAsync(CancellationToken ct = default)
    {
        var response = await SendChameLabAsync(Command.LfAutoScan, [(byte)TagSpecificType.Paradox], timeoutMs: 5000, ct: ct);
        if (response.Status != Status.Success)
            throw new NotSupportedException(string.Format(Strings.Device_LfScanUnsupported, TagSpecificType.Paradox.DisplayName()));
    }

    /// <summary>The LF protocols <see cref="LfAutoScanAsync"/> tries, in the firmware's order.</summary>
    public static readonly TagSpecificType[] LfAutoScanProtocols =
    [
        TagSpecificType.Em410x, TagSpecificType.Viking, TagSpecificType.Jablotron, TagSpecificType.HidProx,
        TagSpecificType.IoProx, TagSpecificType.Paradox, TagSpecificType.FarpointePyramid, TagSpecificType.Pac, TagSpecificType.Idteck,
        TagSpecificType.Indala,
    ];

    /// <summary>
    /// Reads an LF tag of any protocol in <see cref="LfAutoScanProtocols"/> and says which it is.
    /// Firmware with the auto scan tries them all in one command (about a second when no tag
    /// answers); older firmware gets one scan per protocol, half a second each.
    /// </summary>
    public async Task<LfScanResult> LfAutoScanAsync(CancellationToken ct = default)
    {
        if (await ResolveSupportedChameLabCommandAsync(Command.LfAutoScan, ct) is { } autoScanCmd)
        {
            var f = await conn.SendAsync(autoScanCmd, timeoutMs: 5000, ct: ct);
            if (f.Status != Status.LfTagOk)
                throw new ChameleonException(string.Format(Strings.Device_NoLfTag, f.Status.Describe()), f.Status);
            if (f.Data.Length < 2) throw new System.IO.InvalidDataException("Invalid LF auto scan response.");
            var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(f.Data);
            var len = type.LfIdLength();
            var id = f.Data[2..];
            return new LfScanResult(type, len > 0 && id.Length > len ? id[..len] : id);
        }

        foreach (var type in LfAutoScanProtocols)
        {
            try
            {
                if (!type.IsEm410x()) return await LfScanAsync(type, ct);
                var tag = await Em410xScanAsync(ct);
                return new LfScanResult(tag.Type, tag.Id);
            }
            catch (ChameleonException e) when (e.Status == Status.LfTagNoFound ||
                (type is TagSpecificType.Idteck or TagSpecificType.Indala or TagSpecificType.Paradox && e.Status is Status.InvalidCmd or Status.NotImplemented)) { }
        }
        throw new ChameleonException(string.Format(Strings.Device_NoLfTag, Status.LfTagNoFound.Describe()), Status.LfTagNoFound);
    }

    // ---- LF write (T55xx) ---------------------------------------------

    /// <summary>Default T55xx write key used by the firmware (0x20206666).</summary>
    public static readonly byte[] DefaultT55xxKey = [0x20, 0x20, 0x66, 0x66];

    /// <summary>
    /// T55xx keys the firmware tries when a tag is password-protected. Includes
    /// <see cref="DefaultT55xxKey"/>, so a tag ChameLab locked earlier can be re-keyed.
    /// </summary>
    public static readonly byte[][] DefaultT55xxOldKeys =
    [
        [0x20, 0x20, 0x66, 0x66],
        [0x51, 0x24, 0x36, 0x48],
        [0x19, 0x92, 0x04, 0x27]
    ];

    /// <summary>
    /// Writes one page-0 block. T55xx has no write ACK; verify the resulting ID with a scan.
    /// </summary>
    public async Task WriteT55xxBlockAsync(byte block, uint word, byte[]? password, CancellationToken ct = default)
    {
        if (block > 7) throw new ArgumentOutOfRangeException(nameof(block));
        if (password is { Length: not 4 })
            throw new ArgumentException(Strings.Device_T55xxKeyLength);
        var data = new byte[11];
        data[0] = block;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(1), word);
        if (password is not null)
        {
            data[5] = 1;
            password.CopyTo(data, 6);
        }
        await conn.SendExpectAsync(Command.LfT55xxWrite, Status.LfTagOk,
            data, ct: ct);
    }

    /// <summary>
    /// Writes an LF card onto a blank T55xx tag. <paramref name="id"/> is the raw
    /// emulator-ID buffer for the protocol (as produced by a scan or stored on a card).
    /// </summary>
    public async Task WriteLfToT55xxAsync(
        TagSpecificType type, byte[] id, byte[]? newKey = null, IReadOnlyList<byte[]>? oldKeys = null,
        CancellationToken ct = default)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        newKey ??= DefaultT55xxKey;
        oldKeys ??= DefaultT55xxOldKeys;
        if (newKey.Length != 4) throw new ArgumentException(Strings.Device_T55xxKeyLength);

        var cmd = type switch
        {
            TagSpecificType.Em410xElectra => Command.Em410xElectraWriteToT55xx,
            _ when type.IsEm410x() => Command.Em410xWriteToT55xx,
            TagSpecificType.HidProx => Command.HidProxWriteToT55xx,
            TagSpecificType.IoProx => Command.IoProxWriteToT55xx,
            TagSpecificType.Viking => Command.VikingWriteToT55xx,
            TagSpecificType.Pac => Command.PacWriteToT55xx,
            TagSpecificType.Jablotron => Command.JablotronWriteToT55xx,
            TagSpecificType.Idteck => Command.IdteckWriteToT55xx,
            TagSpecificType.Indala => Command.Indala,
            TagSpecificType.FarpointePyramid or TagSpecificType.Paradox => Command.LfT55xxWrite,
            _ => throw new NotSupportedException(string.Format(Strings.Device_CannotWriteT55xx, type.DisplayName())),
        };

        var expected = type.LfIdLength();
        if (expected > 0 && id.Length != expected)
            throw new ArgumentException(string.Format(Strings.Device_IdLengthGot, type.DisplayName(), expected, id.Length));
        if (LfIdValidator.ValidateContent(type, id) is { } contentError)
            throw new ArgumentException(contentError);

        if (type is TagSpecificType.FarpointePyramid or TagSpecificType.Paradox)
        {
            if (type == TagSpecificType.Paradox)
                await RequireParadoxReaderAsync(ct);
            if (oldKeys.Any(k => k.Length != 4)) throw new ArgumentException(Strings.Device_T55xxKeyLength);
            // Use the existing raw-block command, so Pyramid writing also works on
            // firmware that can scan Pyramid but has no dedicated clone command.
            // Re-key protected tags first; no permanent lock bits are set.
            var password = BinaryPrimitives.ReadUInt32BigEndian(newKey);
            foreach (var key in oldKeys)
                await WriteT55xxBlockAsync(7, password, key, ct);
            await WriteT55xxBlockAsync(7, password, newKey, ct);
            await WriteT55xxBlockAsync(7, password, null, ct);
            for (byte block = 1; block <= id.Length / 4; block++)
            {
                var word = BinaryPrimitives.ReadUInt32BigEndian(id.AsSpan((block - 1) * 4, 4));
                await WriteT55xxBlockAsync(block, word, null, ct);
                await WriteT55xxBlockAsync(block, word, newKey, ct);
            }
            // RF/50, FSK2a, password enabled. Write configuration after the complete frame.
            var config = type == TagSpecificType.Paradox ? ParadoxFrame.T55xxConfig | 0x10u : 0x00107090u;
            await WriteT55xxBlockAsync(0, config, null, ct);
            await WriteT55xxBlockAsync(0, config, newKey, ct);
        }
        else
        {
            var buf = new List<byte>();
            if (type == TagSpecificType.Indala) buf.Add(1);
            buf.AddRange(id);
            buf.AddRange(newKey);
            foreach (var k in oldKeys) buf.AddRange(k);
            var f = await conn.SendAsync(cmd, [.. buf], timeoutMs: 5000, ct: ct);
            if (f.Status != Status.LfTagOk)
                throw new ChameleonException(string.Format(Strings.Device_T55xxWriteFailed, f.Status.Describe()), f.Status);
        }

        // A T55xx tag never ACKs a write, so the firmware reports success blindly: a tag
        // locked with a password we don't have silently rejects every block. Read the ID
        // back and confirm it actually landed.
        byte[] readBack;
        try
        {
            // Pass the written HID Prox Wiegand format ID as the scan hint: multiple formats
            // share the same bit length (for example 37-bit H10302 and P10004), so auto-detect
            // can decode the exact same transmitted frame under an earlier format in the table.
            var formatHint = type == TagSpecificType.HidProx && id.Length > 0 ? id[0] : (byte)0;
            readBack = type.IsEm410x()
                ? (await Em410xScanAsync(ct)).Id
                : (await LfScanAsync(type, formatHint, ct)).Id;
        }
        catch (ChameleonException e)
        {
            throw new ChameleonException(
                Strings.Device_T55xxNoReadBack,
                e.Status);
        }
        if (!await LfWriteReadBackMatchesAsync(type, id, readBack, ct))
            throw new ChameleonException(
                Strings.Device_T55xxDifferentId,
                Status.LfTagOk);
    }

    internal async Task<bool> LfWriteReadBackMatchesAsync(TagSpecificType type, byte[] expected, byte[] readBack,
        CancellationToken ct = default)
    {
        if (readBack.AsSpan().SequenceEqual(expected)) return true;

        // A P10004 frame captured by dev.1 may explicitly store bit 0 as 1.
        // Newer firmware represents that same unambiguous default frame with OEM 0.
        if (type != TagSpecificType.HidProx || expected.Length != 13 || readBack.Length != 13 ||
            expected[0] != 0x1C || !expected.AsSpan(0, 12).SequenceEqual(readBack.AsSpan(0, 12)) ||
            expected[11] != 0 || expected[12] != 1 || readBack[12] != 0)
            return false;

        var fc = BinaryPrimitives.ReadUInt32BigEndian(expected.AsSpan(1));
        var cn = BinaryPrimitives.ReadUInt32BigEndian(expected.AsSpan(6));
        var data = ((ulong)(fc & 0x1FFF) << 23) | ((ulong)(cn & 0x3FFFF) << 5);
        if (BitOperations.PopCount((data >> 18) & 0x3FFFF) % 2 != 0 ||
            BitOperations.PopCount((data >> 1) & 0x3FFFF) % 2 == 0)
            return false;

        // Old firmware that discarded bit 0 would still read as H10302 in auto mode.
        try { return (await LfScanAsync(type, ct)).Id.AsSpan().SequenceEqual(readBack); }
        catch (ChameleonException) { return false; }
    }

    /// <summary>
    /// Clones a 5-byte EM410x ID onto an EM4205 / EM4305 tag. The firmware writes the
    /// data words and the configuration word, then reads the EM410x ID back itself:
    /// <see cref="Status.CmdErr"/> means the read-back did not match.
    /// </summary>
    /// <param name="password">The tag's 4-byte password when it requires login to write.</param>
    public async Task WriteEm410xToEm4x05Async(byte[] id, byte[]? password = null, CancellationToken ct = default)
    {
        if (id.Length != 5)
            throw new ArgumentException(string.Format(Strings.Device_IdLengthGot, TagSpecificType.Em410x.DisplayName(), 5, id.Length));
        if (password is { Length: not 4 }) throw new ArgumentException(Strings.Common_Password4Bytes);
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        byte[] data = password is null ? id : [.. id, .. password];
        var f = await SendChameLabAsync(Command.Em410xWriteToEm4x05, data, timeoutMs: 5000, ct: ct);
        if (f.Status == Status.CmdErr)
            throw new ChameleonException(Strings.Device_Em4305NotVerified, f.Status);
        if (f.Status != Status.LfTagOk)
            throw new ChameleonException(string.Format(Strings.Device_Em4305WriteFailed, f.Status.Describe()), f.Status);
    }

    // ---- MIFARE Classic ------------------------------------------------

    public async Task<bool> Mf1AuthAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct = default) =>
        await Mf1AuthStatusAsync(block, keyType, key, ct) == Status.HfTagOk;

    /// <summary>
    /// Authenticates and returns the device status: <see cref="Status.HfTagOk"/>, <see cref="Status.MfErrAuth"/>
    /// for a wrong key, or an RF error (tag lost, CRC, parity…) that says nothing about the key.
    /// </summary>
    internal async Task<Status> Mf1AuthStatusAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct, bool drain = false)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.");
        var data = new byte[8];
        data[0] = (byte)keyType;
        data[1] = (byte)block;
        key.CopyTo(data, 2);
        ct.ThrowIfCancellationRequested();
        // Auto retains a successful reply before honoring Stop, just like batches.
        var f = await conn.SendAsync(Command.Mf1AuthOneKeyBlock, data, ct: drain ? default : ct);
        return f.Status;
    }

    public async Task<byte[]> Mf1ReadBlockAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct = default)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.");
        var data = new byte[8];
        data[0] = (byte)keyType;
        data[1] = (byte)block;
        key.CopyTo(data, 2);
        var f = await conn.SendExpectAsync(Command.Mf1ReadOneBlock, Status.HfTagOk, data, ct: ct);
        return f.Data;
    }

    public async Task<bool> Mf1WriteBlockAsync(int block, MfKeyType keyType, byte[] key, byte[] blockData, CancellationToken ct = default)
    {
        if (key.Length != 6) throw new ArgumentException("Key must be 6 bytes.");
        if (blockData.Length != 16) throw new ArgumentException(Strings.Device_BlockLength);
        var data = new byte[24];
        data[0] = (byte)keyType;
        data[1] = (byte)block;
        key.CopyTo(data, 2);
        blockData.CopyTo(data, 8);
        var f = await conn.SendAsync(Command.Mf1WriteOneBlock, data, ct: ct);
        return f.Status == Status.HfTagOk;
    }

    public async Task<bool> Mf1IsSupportedAsync(CancellationToken ct = default)
    {
        var f = await conn.SendAsync(Command.Mf1DetectSupport, ct: ct);
        return f.Status == Status.HfTagOk;
    }

    /// <summary>Writes one or more consecutive 16-byte blocks into emulator memory.</summary>
    public Task Mf1WriteEmuBlockDataAsync(int startBlock, byte[] blockData, CancellationToken ct = default)
    {
        if (blockData.Length == 0 || blockData.Length % 16 != 0)
            throw new ArgumentException(Strings.Device_EmulatorBlocks);
        var data = new byte[1 + blockData.Length];
        data[0] = (byte)startBlock;
        blockData.CopyTo(data, 1);
        return conn.SendExpectAsync(Command.Mf1WriteEmuBlockData, Status.Success, data, timeoutMs: 5000, ct: ct);
    }

    /// <summary>Reads <paramref name="count"/> consecutive blocks from emulator memory.</summary>
    public async Task<byte[]> Mf1ReadEmuBlockDataAsync(int startBlock, int count, CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1ReadEmuBlockData, Status.Success,
            [(byte)startBlock, (byte)count], timeoutMs: 5000, ct: ct);
        return f.Data;
    }

    // ---- MIFARE Classic dump / clone ----------------------------------

    /// <summary>
    /// Reads a complete MIFARE Classic card in reader mode, trying each key in
    /// <paramref name="keyDict"/> (key A then key B) per sector. Blocks whose
    /// sector key is not found are left unread. Reports one tick per sector, and
    /// per-block states to <paramref name="blocks"/> (first a Pending tick covering
    /// the whole card, so a listener can size itself). The card's size comes from
    /// <paramref name="type"/> when given (the user's choice), else from live address probes (SAK fallback).
    /// With <paramref name="existing"/>, keeps known keys and blocks and only fills missing ones.
    /// </summary>
    public async Task<MifareDump> ReadMifareClassicAsync(
        IReadOnlyList<byte[]> keyDict,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default,
        IProgress<MifareBlockProgress>? blocks = null,
        IProgress<MifareKeyProgress>? keyProgress = null,
        MifareClassicType? type = null,
        MifareDump? existing = null,
        MifareKeySearchOptions? keySearch = null)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await Hf14aScanAsync(ct);
        if (tags.Count == 0)
            throw new ChameleonException(Strings.Recovery_NoHfTag, Status.HfTagNo);

        var tag = tags[0];
        var detectedType = type ?? existing?.Type ?? await DetectMifareClassicTypeAsync(ct) ?? MifareClassic.FromSak(tag.Sak);
        if (existing is not null && (!existing.Uid.AsSpan().SequenceEqual(tag.Uid)
            || existing.Type != detectedType))
            throw new InvalidOperationException(Strings.Recovery_CardChanged);
        var dump = existing ?? new MifareDump(detectedType, tag.Uid, tag.Atqa, tag.Sak);
        var sectors = dump.SectorCount;
        var recovered = dump.RecoveredBlocks;
        // Keys that already opened a sector: cards usually reuse them, so each type's
        // working keys are tried first (with retries) before the dictionary pass.
        var foundA = dump.KeyA.OfType<byte[]>().ToList();
        var foundB = dump.KeyB.OfType<byte[]>().ToList();
        if (existing is null) blocks?.Report(new MifareBlockProgress(0, dump.BlockCount, MifareBlockState.Pending));

        try
        {
            // One firmware batch pass fills most keys up front; the per-sector loop below then only
            // searches the few it missed and reads the blocks. Keeps what it found if the card leaves.
            // When the batch ran it already tried the whole dictionary, so the per-sector loop must not
            // repeat it (that doubled the time on a big dictionary) - it only tries the keys that opened
            // other sectors and reads blocks.
            if (keySearch is not null)
                await SearchConfiguredMifareKeysAsync(dump, keyDict, keySearch, onlyMissingData: true, keyProgress, ct);
            var batched = keySearch is not null || await TryBatchRecoverKeysAsync(dump, keyDict, onlyMissingData: true, keyProgress, ct);
            var searchDict = batched ? [] : keyDict;
            foundA = dump.KeyA.OfType<byte[]>().ToList();
            foundB = dump.KeyB.OfType<byte[]>().ToList();

            for (var s = 0; s < sectors; s++)
            {
                ct.ThrowIfCancellationRequested();
                var first = MifareClassic.SectorFirstBlock(s);
                var count = MifareClassic.BlocksInSector(s);
                // A resumed dictionary pass only works on sectors with missing data.
                if (Enumerable.Range(first, count).All(b => dump.GetBlock(b) is { Length: 16 }))
                {
                    progress?.Report(new MifareProgress(s + 1, sectors, recovered));
                    continue;
                }
                blocks?.Report(new MifareBlockProgress(first, count, MifareBlockState.Reading));

                // Both keys are searched independently: a sector may hand out data under
                // key A, key B or both, and the trailer only yields the key used to read it.
                // Key A joins the known keys before key B is searched, so the same sector's B tries it first.
                if (keySearch is null) dump.KeyA[s] ??= await FindSectorKeyAsync(first, MfKeyType.A, s, searchDict, foundA, foundB, keyProgress, ct);
                if (dump.KeyA[s] is { } ka && !foundA.Any(k => k.AsSpan().SequenceEqual(ka))) foundA.Add(ka);
                if (keySearch is null) dump.KeyB[s] ??= await FindSectorKeyAsync(first, MfKeyType.B, s, searchDict, foundB, foundA, keyProgress, ct);
                if (dump.KeyB[s] is { } kb && !foundB.Any(k => k.AsSpan().SequenceEqual(kb))) foundB.Add(kb);

                if (dump.KeyA[s] is null && dump.KeyB[s] is null)
                {
                    blocks?.Report(new MifareBlockProgress(first, count, MifareBlockState.NoKey));
                }
                else
                {
                    for (var b = 0; b < count; b++)
                    {
                        var block = first + b;
                        if (dump.GetBlock(block) is not null) continue;
                        blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.Reading));
                        if (await ReadBlockWithEitherKeyAsync(block, dump.KeyA[s], dump.KeyB[s], ct) is { } data)
                        {
                            if (MifareClassic.IsTrailer(block)) dump.SetTrailerFromCard(s, data);
                            else dump.SetBlock(block, data);
                            recovered++;
                            blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.Read));
                        }
                        else blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.ReadError));
                    }
                }

                progress?.Report(new MifareProgress(s + 1, sectors, recovered));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped by the user: keep what was read so far so a partial dump can still be saved.
        }

        dump.FillRecoveredKeys();
        return dump;
    }

    /// <summary>Searches keys without reading or modifying card memory. The target UID is checked
    /// before using any keys retained from an earlier recovery operation.</summary>
    public async Task FindMifareKeysAsync(MifareDump target, IReadOnlyList<byte[]> keyDict,
        IProgress<MifareKeyProgress>? keyProgress = null, CancellationToken ct = default,
        MifareKeySearchOptions? options = null)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await Hf14aScanAsync(ct);
        if (tags.Count != 1 || !target.Uid.AsSpan().SequenceEqual(tags[0].Uid))
            throw new InvalidOperationException(Strings.Device_TargetChanged);
        if (options is not null)
        {
            await SearchConfiguredMifareKeysAsync(target, keyDict, options, onlyMissingData: false, keyProgress, ct);
            return;
        }
        // Fill what the firmware batch pass can before falling back to the per-sector search. When it
        // ran it already tried the whole dictionary, so the per-sector loop only retries the keys that
        // opened other sectors - repeating the dictionary would double the time for nothing.
        var batched = await TryBatchRecoverKeysAsync(target, keyDict, onlyMissingData: false, keyProgress, ct);
        var searchDict = batched ? [] : keyDict;
        var knownA = target.KeyA.OfType<byte[]>().ToList();
        var knownB = target.KeyB.OfType<byte[]>().ToList();
        for (var s = 0; s < target.SectorCount; s++)
        {
            ct.ThrowIfCancellationRequested();
            var first = MifareClassic.SectorFirstBlock(s);
            target.KeyA[s] ??= await FindSectorKeyAsync(first, MfKeyType.A, s, searchDict, knownA, knownB, keyProgress, ct);
            if (target.KeyA[s] is { } a && !knownA.Any(k => k.AsSpan().SequenceEqual(a))) knownA.Add(a);
            target.KeyB[s] ??= await FindSectorKeyAsync(first, MfKeyType.B, s, searchDict, knownB, knownA, keyProgress, ct);
            if (target.KeyB[s] is { } b && !knownB.Any(k => k.AsSpan().SequenceEqual(b))) knownB.Add(b);
        }
    }

    /// <summary>
    /// One firmware batch pass (<see cref="CheckMifareKeysOfSectorsAsync"/>) over every sector key
    /// still missing from <paramref name="dump"/>, when the firmware supports it. Found keys are
    /// written into the dump and reported through <paramref name="keyProgress"/>, so the per-sector
    /// search that follows only works on what the batch could not open. With
    /// <paramref name="onlyMissingData"/> it skips sectors whose blocks are already all present.
    /// Does nothing on firmware without the command. Rejected commands allow a per-sector fallback;
    /// cancellation, card loss, timeouts and disconnections propagate with found keys preserved.
    /// </summary>
    /// <returns>true once the firmware has checked the whole dictionary against every requested pair
    /// (so the caller must not run the per-sector dictionary search again - that would double the work
    /// and the time, which is what made a big dictionary look like it hung). false means no batch ran:
    /// the firmware lacks the command, or the batch failed, so the per-sector search still owns the
    /// dictionary.</returns>
    private async Task<bool> TryBatchRecoverKeysAsync(
        MifareDump dump, IReadOnlyList<byte[]> keyDict, bool onlyMissingData,
        IProgress<MifareKeyProgress>? keyProgress, CancellationToken ct)
    {
        if (!await SupportsBatchKeyCheckAsync(ct)) return false;

        var wanted = new List<(int Sector, MfKeyType Type)>();
        for (var s = 0; s < dump.SectorCount; s++)
        {
            if (onlyMissingData && Enumerable
                    .Range(MifareClassic.SectorFirstBlock(s), MifareClassic.BlocksInSector(s))
                    .All(b => dump.GetBlock(b) is { Length: 16 }))
                continue;
            if (dump.KeyA[s] is null) wanted.Add((s, MfKeyType.A));
            if (dump.KeyB[s] is null) wanted.Add((s, MfKeyType.B));
        }
        if (wanted.Count == 0) return true;

        var keys = dump.KeyA.Concat(dump.KeyB).OfType<byte[]>().Concat(keyDict).Where(k => k.Length == 6)
            .DistinctBy(Convert.ToHexString).ToArray();
        if (keys.Length == 0) return true;

        void Found((int Sector, MfKeyType Type) pair, byte[] key)
        {
            var (sector, type) = pair;
            if (type == MfKeyType.A ? dump.KeyA[sector] is not null : dump.KeyB[sector] is not null) return;
            if (type == MfKeyType.A) dump.KeyA[sector] ??= key;
            else dump.KeyB[sector] ??= key;
            keyProgress?.Report(new MifareKeyProgress(sector, type, MifareKeyPhase.Found, 0, 0, key));
        }

        try
        {
            await CheckMifareKeysOfSectorsAsync(wanted, keys,
                onFound: Found, ct: ct, onChecking: (pairs, done) =>
                {
                    foreach (var (sector, type) in pairs)
                        keyProgress?.Report(new MifareKeyProgress(sector, type, MifareKeyPhase.Searching,
                            done, keys.Length, null) { IsBatch = true });
                });
            return true;
        }
        catch (Exception ex) when (ex is NotSupportedException ||
            ex is ChameleonException { Status: not Status.HfTagNo })
        {
            // Batch failed partway: keep what it found, let the per-sector search retry the dictionary.
            return false;
        }
    }

    private sealed class DelegateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    /// <summary>
    /// Searches <paramref name="keyDict"/> for a key of type <paramref name="kt"/> that opens
    /// the sector (authenticating against <paramref name="block"/>). Keys that already opened other
    /// sectors go first: this type's (<paramref name="known"/>), then the other type's
    /// (<paramref name="knownOther"/>), as cards often use one key for both. Reports its progress
    /// to <paramref name="keyProgress"/>. Null if none is found.
    /// </summary>
    private async Task<byte[]?> FindSectorKeyAsync(
        int block, MfKeyType kt, int sector, IReadOnlyList<byte[]> keyDict,
        IReadOnlyList<byte[]> known, IReadOnlyList<byte[]> knownOther,
        IProgress<MifareKeyProgress>? keyProgress, CancellationToken ct, MifareRecoverySession? session = null)
    {
        bool Untested(byte[] key) => session?.Rejected.Contains((MifareClassic.SectorTrailerBlock(sector), kt,
            MifareRecoverySession.Value(key))) != true;
        var preferred = known.Concat(knownOther).Where(Untested).DistinctBy(k => Convert.ToHexString(k)).ToArray();
        var seen = preferred.Select(k => Convert.ToHexString(k)).ToHashSet();
        var candidates = keyDict.Where(k => Untested(k) && seen.Add(Convert.ToHexString(k))).ToArray();
        var total = preferred.Length + candidates.Length;
        var completed = 0;
        keyProgress?.Report(new MifareKeyProgress(sector, kt, MifareKeyPhase.Searching, 0, total, null));

        // Count known-key checks too; a quick hit is one actual attempt, not a full dictionary pass.
        foreach (var key in preferred)
        {
            var ok = session is null ? await AuthKnownKeyAsync(block, kt, key, ct)
                : await AuthSessionKeyAsync(block, kt, key, session, ct);
            completed++;
            keyProgress?.Report(new MifareKeyProgress(sector, kt,
                ok ? MifareKeyPhase.Found : MifareKeyPhase.Searching, completed, total, ok ? key : null));
            if (ok) return key;
        }

        // Throttle dictionary ticks, but keep one consistent count across both search stages.
        var step = Math.Max(1, total / 50);
        for (var i = 0; i < candidates.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var candidate = candidates[i];
            bool ok;
            try { ok = session is null ? await Mf1AuthAsync(block, kt, candidate, ct)
                : await AuthSessionKeyAsync(block, kt, candidate, session, ct); }
            catch (Exception) when (session is not null) { throw; }
            catch (Exception ex) when (IsRfFailure(ex)) { ok = false; }
            completed++;
            if (ok)
            {
                keyProgress?.Report(new MifareKeyProgress(sector, kt, MifareKeyPhase.Found, completed, total, candidate));
                return candidate;
            }
            if (i % step == 0)
                keyProgress?.Report(new MifareKeyProgress(sector, kt, MifareKeyPhase.Searching, completed, total, null));
        }

        keyProgress?.Report(new MifareKeyProgress(sector, kt, MifareKeyPhase.NotFound, completed, total, null));
        return null;
    }

    private async Task<bool> AuthSessionKeyAsync(int block, MfKeyType type, byte[] key, MifareRecoverySession session, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var attempt = 0; attempt < RfAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var status = await Mf1AuthStatusAsync(block, type, key, ct, drain: true);
            if (status == Status.HfTagOk) { session.RecordAuthentication(System.Diagnostics.Stopwatch.GetElapsedTime(started)); return true; }
            if (status == Status.MfErrAuth)
            {
                session.Rejected.Add((MifareClassic.SectorTrailerBlock(MifareClassic.SectorOfBlock(block)), type, MifareRecoverySession.Value(key)));
                session.RecordAuthentication(System.Diagnostics.Stopwatch.GetElapsedTime(started));
                return false;
            }
            if (status == Status.HfTagNo) throw new ChameleonException(Strings.Recovery_CardRemoved, status);
            if (status is not (Status.HfErrStat or Status.HfErrCrc or Status.HfCollision or Status.HfErrBcc or Status.HfErrParity or Status.HfErrAts))
                throw new ChameleonException(Strings.Recovery_AuthFailed, status);
        }
        return false;
    }

    /// <summary>Reads one block with key A, falling back to key B; null if neither opens it.</summary>
    private async Task<byte[]?> ReadBlockWithEitherKeyAsync(int block, byte[]? keyA, byte[]? keyB, CancellationToken ct)
    {
        if (keyA is not null && await ReadBlockWithRetryAsync(block, MfKeyType.A, keyA, ct) is { } a) return a;
        if (keyB is not null && await ReadBlockWithRetryAsync(block, MfKeyType.B, keyB, ct) is { } b) return b;
        return null;
    }

    /// <summary>How many times a single RF exchange is attempted before it counts as failed.</summary>
    private const int RfAttempts = 4;

    /// <summary>
    /// A failed RF exchange worth retrying or skipping: not a cancellation and not a lost link,
    /// which would otherwise fail every remaining key and block one by one.
    /// </summary>
    private bool IsRfFailure(Exception ex) =>
        ex is not (OperationCanceledException or ChameleonDisconnectedException) && !conn.IsClosed;

    /// <summary>
    /// Authenticates with a key that opened another sector, retrying transient RF failures
    /// (a card slightly off the antenna drops individual exchanges). A plain "wrong key" answer
    /// is final: retrying it would only cost time for every known key that doesn't fit.
    /// </summary>
    private async Task<bool> AuthKnownKeyAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct)
    {
        for (var i = 0; i < RfAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                switch (await Mf1AuthStatusAsync(block, keyType, key, ct))
                {
                    case Status.HfTagOk: return true;
                    case Status.MfErrAuth: return false;
                }
            }
            catch (Exception ex) when (IsRfFailure(ex)) { /* retry */ }
        }
        return false;
    }

    /// <summary>Reads one block, retrying transient RF failures; null if it never comes back.</summary>
    private async Task<byte[]?> ReadBlockWithRetryAsync(int block, MfKeyType keyType, byte[] key, CancellationToken ct)
    {
        for (var i = 0; i < RfAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var data = await Mf1ReadBlockAsync(block, keyType, key, ct);
                if (data.Length == 16) return data;
            }
            catch (Exception ex) when (IsRfFailure(ex)) { /* retry */ }
        }
        return null;
    }

    /// <summary>
    /// Loads a dump into the device's currently active slot so it can be
    /// emulated: sets the slot tag type, writes every known block into
    /// emulator memory, then persists the slot to flash.
    /// </summary>
    public async Task LoadMifareDumpToActiveSlotAsync(
        MifareDump dump,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default)
    {
        await SetDeviceModeAsync(DeviceMode.Tag, ct);
        var slot = await GetActiveSlotAsync(ct);
        var tagType = MifareClassic.ToSlotTagType(dump.Type);
        await SetSlotTagTypeAsync(slot, tagType, ct);
        await SetSlotDataDefaultAsync(slot, tagType, ct);
        await SetSlotEnableAsync(slot, TagSenseType.Hf, enabled: true, ct);

        // Write the known blocks in contiguous runs (fewer, larger frames).
        var written = 0;
        var block = 0;
        while (block < dump.BlockCount)
        {
            if (dump.GetBlock(block) is null) { block++; continue; }
            var runStart = block;
            var run = new List<byte>();
            while (block < dump.BlockCount && dump.GetBlock(block) is { } bd)
            {
                run.AddRange(bd);
                block++;
                if (block - runStart >= 16) break; // cap frame size
            }
            await Mf1WriteEmuBlockDataAsync(runStart, [.. run], ct);
            written += (block - runStart);
            progress?.Report(new MifareProgress(block, dump.BlockCount, written));
        }

        await SaveSlotConfigAsync(ct);
    }

    // ---- Emulator data (active slot) ----------------------------------

    /// <summary>Sets UID / ATQA / SAK / ATS answered by the active HF slot.</summary>
    public Task Hf14aSetAntiCollDataAsync(byte[] uid, byte[] atqa, byte sak, byte[] ats, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Hf14aSetAntiCollData, Status.Success, EncodeHf14aAntiColl(uid, atqa, sak, ats), ct: ct);

    /// <summary>Sets the ID emulated by the active LF slot for the given LF tag type.</summary>
    public async Task SetLfEmulatorIdAsync(TagSpecificType type, byte[] id, CancellationToken ct = default)
    {
        if (type is TagSpecificType.Indala or TagSpecificType.Paradox)
        {
            if (!await HasCommandAsync(Command.LfSetSlotEmuId, ct))
                throw new NotSupportedException(string.Format(Strings.Device_CannotEmulate, type.DisplayName()));
            await SetLfEmulatorIdAsync(await GetActiveSlotAsync(ct), type, id, ct);
            return;
        }
        var cmd = type switch
        {
            _ when type.IsEm410x() => Command.Em410xSetEmuId,
            TagSpecificType.HidProx => Command.HidProxSetEmuId,
            TagSpecificType.IoProx => Command.IoProxSetEmuId,
            TagSpecificType.Viking => Command.VikingSetEmuId,
            TagSpecificType.Pac => Command.PacSetEmuId,
            TagSpecificType.Jablotron => Command.JablotronSetEmuId,
            TagSpecificType.Idteck => Command.IdteckSetEmuId,
            TagSpecificType.FarpointePyramid => Command.PyramidSetEmuId,
            _ => throw new NotSupportedException(string.Format(Strings.Device_CannotEmulate, type.DisplayName())),
        };
        var len = type.LfIdLength();
        if (len > 0 && id.Length != len)
            throw new ArgumentException(string.Format(Strings.Device_IdLengthGot, type.DisplayName(), len, id.Length));
        await conn.SendExpectAsync(cmd, Status.Success, id, ct: ct);
    }

    /// <summary>Writes whole 4-byte pages into the active Ultralight / NTAG slot.</summary>
    public Task Mf0WriteEmuPagesAsync(int startPage, byte[] pages, CancellationToken ct = default)
    {
        if (pages.Length == 0 || pages.Length % 4 != 0)
            throw new ArgumentException(Strings.Device_PageData);
        var data = new byte[2 + pages.Length];
        data[0] = (byte)startPage;
        data[1] = (byte)(pages.Length / 4);
        pages.CopyTo(data, 2);
        return conn.SendExpectAsync(Command.Mf0NtagWriteEmuPageData, Status.Success, data, timeoutMs: 5000, ct: ct);
    }

    public Task Mf0SetVersionDataAsync(byte[] version, CancellationToken ct = default) =>
        version.Length == 8
            ? conn.SendExpectAsync(Command.Mf0NtagSetVersionData, Status.Success, version, ct: ct)
            : throw new ArgumentException("Ultralight version must be 8 bytes.");

    public Task Mf0SetSignatureDataAsync(byte[] signature, CancellationToken ct = default) =>
        signature.Length == 32
            ? conn.SendExpectAsync(Command.Mf0NtagSetSignatureData, Status.Success, signature, ct: ct)
            : throw new ArgumentException("Ultralight signature must be 32 bytes.");

    public Task Mf0SetCounterAsync(int index, int value, bool resetTearing, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf0NtagSetCounterData, Status.Success, [
            (byte)(index | (resetTearing ? 0x80 : 0)),
            (byte)(value & 0xFF), (byte)((value >> 8) & 0xFF), (byte)((value >> 16) & 0xFF)
        ], ct: ct);

    public Task Mf0ResetAuthCountAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.Mf0NtagResetAuthCnt, Status.Success, ct: ct);

    /// <summary>
    /// Emulates a saved card in <paramref name="slot1Based"/>: switches to tag
    /// mode, activates and enables the slot, sets its type and default data,
    /// uploads identity + memory, names it after the card and saves to flash.
    /// Progress reports written blocks/pages.
    /// </summary>
    /// <summary>
    /// Writes a saved card into <paramref name="slot1Based"/> (without switching the active slot on
    /// firmware that supports slot-addressed commands, unless <paramref name="activateSlot"/> is true),
    /// uploads identity + memory, names it after the card and saves to flash.
    /// Progress reports written blocks/pages.
    /// </summary>
    public async Task LoadCardToSlotAsync(
        CardSave card, int slot1Based,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default,
        bool activateSlot = false)
    {
        var sense = card.Tag.SenseType();
        if (sense == TagSenseType.Undefined)
            throw new NotSupportedException(Strings.Device_PickTagType);
        var tag = SlotTypeFor(card.Tag);
        if (await TryLoadCardViaProfilesAsync(card, sense, tag, slot1Based, progress, ct, activateSlot))
            return;

        var useSlotCmds = await SupportsSlotLoadAsync(sense, tag, ct);

        if (activateSlot || !useSlotCmds)
        {
            await SetDeviceModeAsync(DeviceMode.Tag, ct);
            await SetSlotEnableAsync(slot1Based, sense, enabled: true, ct);
            await SetActiveSlotAsync(slot1Based, ct);
        }
        else
        {
            await SetSlotEnableAsync(slot1Based, sense, enabled: true, ct);
        }
        await SetSlotTagTypeAsync(slot1Based, tag, ct);
        await SetSlotDataDefaultAsync(slot1Based, tag, ct);

        if (sense == TagSenseType.Lf)
        {
            if (useSlotCmds)
                await SetLfEmulatorIdAsync(slot1Based, tag, card.Uid, ct);
            else
                await SetLfEmulatorIdAsync(tag, card.Uid, ct);
        }
        else
        {
            if (card.Uid.Length > 0)
            {
                var atqa = card.Atqa.Length == 2 ? card.Atqa : [0x04, 0x00];
                if (useSlotCmds)
                    await Hf14aSetAntiCollDataAsync(slot1Based, card.Uid, atqa, card.Sak, card.Ats, ct);
                else
                    await Hf14aSetAntiCollDataAsync(card.Uid, atqa, card.Sak, card.Ats, ct);
            }

            if (tag.IsMifareClassic())
            {
                await WriteMf1BlocksAsync(card.Data, tag.MifareClassicBlocks(), progress, ct, useSlotCmds ? slot1Based : null);
                if (card.Extra.MifareInfo?.Prng is { } prng)
                {
                    var staticNonce = prng == MifareClassicPrngType.Static ? card.Extra.MifareInfo.StaticNonce : null;
                    if (useSlotCmds)
                        await SetMf1PrngConfigAsync(slot1Based, prng, staticNonce, ct);
                    else
                        await TryApplyMf1PrngAsync(prng, staticNonce, ct);
                }
            }
            else if (tag.IsUltralight())
            {
                await WriteUltralightAsync(card, tag, progress, ct, useSlotCmds ? slot1Based : null);
            }
        }

        await SetSlotNickAsync(slot1Based, sense, SlotNickFor(card), ct);
        try { await SetSlotColorModeAsync(slot1Based, sense, DeviceSlotColorMode.Card, card.Color, ct); }
        catch (ChameleonException) { /* older firmware: no per-card LED colors */ }
        await SaveSlotConfigAsync(ct);
    }

    /// <summary>
    /// Firmware rejects legacy SetSlotTagType/SetSlotDataDefault on slots backed by a stored
    /// profile list; replace the stored list directly so callers like mfkey32 continue to work.
    /// </summary>
    private async Task<bool> TryLoadCardViaProfilesAsync(
        CardSave card, TagSenseType sense, TagSpecificType tag, int slot1Based,
        IProgress<MifareProgress>? progress, CancellationToken ct, bool activateSlot)
    {
        var hf = sense == TagSenseType.Hf;
        if (hf ? !await SupportsManualHfProfilesAsync(ct) : !await SupportsManualLfProfilesAsync(ct))
            return false;

        return await WithSlotLockAsync(async () =>
        {
            var page = await ReadProfilePageAsync(slot1Based, hf, 0, ct);
            if (!page.Stored)
                return false;

            if (hf)
            {
                var entry = new StoredHfCard(0, HfCompactCodec.FromCardSave(card), ProfileMetadata.FromCard(card));
                await SetHfProfilesAsync(slot1Based,
                    new HfCardList([entry], SelectedIndex: 0, Revision: page.Revision, IsStored: true), ct);
                var total = tag.IsMifareClassic() ? Math.Min(card.Data.Count, tag.MifareClassicBlocks())
                    : tag.IsUltralight() ? Math.Min(card.Data.Count, tag.UltralightPages())
                    : 0;
                if (total > 0) progress?.Report(new MifareProgress(total, total, total));
            }
            else
            {
                var entry = new LfCycleCard(tag, card.Uid);
                await SetLfProfilesAsync(slot1Based,
                    new LfCardList([entry], SelectedIndex: 0, Revision: page.Revision,
                        Metadata: [ProfileMetadata.FromCard(card)]), ct);
            }

            if (activateSlot)
            {
                await SetDeviceModeAsync(DeviceMode.Tag, ct);
                await SetSlotEnableAsync(slot1Based, sense, enabled: true, ct);
                await SetActiveSlotAsync(slot1Based, ct);
            }
            else
            {
                await SetSlotEnableAsync(slot1Based, sense, enabled: true, ct);
            }

            await SetSlotNickAsync(slot1Based, sense, SlotNickFor(card), ct);
            try { await SetSlotColorModeAsync(slot1Based, sense, DeviceSlotColorMode.Card, card.Color, ct); }
            catch (ChameleonException) { /* older firmware: no per-card LED colors */ }
            await SaveSlotConfigAsync(ct);
            return true;
        }, ct);
    }

    private async Task<bool> SupportsSlotLoadAsync(TagSenseType sense, TagSpecificType tag, CancellationToken ct)
    {
        if (sense == TagSenseType.Lf)
            return await HasCommandAsync(Command.LfSetSlotEmuId, ct);
        if (!await HasCommandAsync(Command.Hf14aSetSlotAntiColl, ct))
            return false;
        if (tag.IsMifareClassic())
            return await HasCommandAsync(Command.Mf1WriteSlotEmuBlockData, ct)
                && await HasCommandAsync(Command.Mf1SetSlotEmulatorConfig, ct);
        if (tag.IsUltralight())
            return await HasCommandAsync(Command.Mf0NtagWriteSlotEmuPageData, ct)
                && await HasCommandAsync(Command.Mf0NtagSetSlotEmulatorConfig, ct);
        return true;
    }

    /// <summary>Whether the firmware can read this card's memory without making its slot active.</summary>
    public async Task<bool> SupportsSlotReadAsync(TagSenseType sense, TagSpecificType tag, CancellationToken ct)
    {
        if (sense == TagSenseType.Lf)
            return await HasCommandAsync(Command.LfGetSlotEmuId, ct);
        if (!await HasCommandAsync(Command.Hf14aGetSlotAntiColl, ct))
            return false;
        if (tag.IsMifareClassic())
            return await HasCommandAsync(Command.Mf1ReadSlotEmuBlockData, ct)
                && await HasCommandAsync(Command.Mf1GetSlotEmulatorConfig, ct);
        if (tag.IsUltralight())
            return await HasCommandAsync(Command.Mf0NtagReadSlotEmuPageData, ct)
                && await HasCommandAsync(Command.Mf0NtagGetSlotEmulatorConfig, ct);
        return true;
    }

    /// <summary>The slot tag type a card is emulated with.</summary>
    /// <remarks>EM410x sub-variants (16/32/64) are emulated by the plain EM410x slot type.</remarks>
    public static TagSpecificType SlotTypeFor(TagSpecificType tag) =>
        tag.IsEm410x() && tag != TagSpecificType.Em410xElectra ? TagSpecificType.Em410x : tag;

    /// <summary>The slot nick <see cref="LoadCardToSlotAsync"/> gives a card (its name, cut to 32 UTF-8 bytes).</summary>
    public static string SlotNickFor(CardSave card)
    {
        var name = string.IsNullOrWhiteSpace(card.Name) ? SlotTypeFor(card.Tag).DisplayName() : card.Name;
        while (Encoding.UTF8.GetByteCount(name) > 32) name = name[..^1];
        return name;
    }

    /// <summary>The slot still holds what <see cref="LoadCardToSlotAsync"/> put there for this card (same type and nick).</summary>
    public static bool SlotHoldsCard(SlotInfo slot, CardSave card)
    {
        var sense = card.Tag.SenseType();
        if (sense == TagSenseType.Undefined) return false;
        var (type, enabled, nick) = sense == TagSenseType.Lf
            ? (slot.LfType, slot.LfEnabled, slot.LfNick)
            : (slot.HfType, slot.HfEnabled, slot.HfNick);
        return enabled && type == SlotTypeFor(card.Tag) && nick == SlotNickFor(card);
    }

    /// <summary>Uploads known 16-byte blocks in contiguous runs; empty entries are skipped.</summary>
    private async Task WriteMf1BlocksAsync(
        IReadOnlyList<byte[]> blocks, int maxBlocks, IProgress<MifareProgress>? progress, CancellationToken ct, int? slot1Based = null)
    {
        var total = Math.Min(blocks.Count, maxBlocks);
        var written = 0;
        var block = 0;
        while (block < total)
        {
            if (blocks[block].Length != 16) { block++; continue; }
            var runStart = block;
            var run = new List<byte>();
            while (block < total && blocks[block].Length == 16 && block - runStart < 16)
                run.AddRange(blocks[block++]);
            if (slot1Based is { } s)
                await Mf1WriteSlotEmuBlockDataAsync(s, runStart, [.. run], ct);
            else
                await Mf1WriteEmuBlockDataAsync(runStart, [.. run], ct);
            written += block - runStart;
            progress?.Report(new MifareProgress(block, total, written));
        }
    }

    private async Task WriteUltralightAsync(
        CardSave card, TagSpecificType tag, IProgress<MifareProgress>? progress, CancellationToken ct, int? slot1Based = null)
    {
        var total = Math.Min(card.Data.Count, tag.UltralightPages());
        const int pagesPerFrame = 16;
        for (var page = 0; page < total; page += pagesPerFrame)
        {
            var chunk = new List<byte>();
            for (var p = page; p < Math.Min(total, page + pagesPerFrame); p++)
            {
                var d = card.Data[p];
                chunk.AddRange(d.Length == 4 ? d : new byte[4]);
            }
            if (slot1Based is { } s)
                await Mf0WriteSlotEmuPagesAsync(s, page, [.. chunk], ct);
            else
                await Mf0WriteEmuPagesAsync(page, [.. chunk], ct);
            var done = Math.Min(total, page + pagesPerFrame);
            progress?.Report(new MifareProgress(done, total, done));
        }

        if (slot1Based is { } targetSlot)
        {
            byte mask = 0;
            byte[]? version = card.Extra.UltralightVersion.Length == 8 ? card.Extra.UltralightVersion : null;
            byte[]? signature = card.Extra.UltralightSignature.Length == 32 ? card.Extra.UltralightSignature : null;
            IReadOnlyList<int>? counters = card.Extra.UltralightCounters.Count > 0 ? card.Extra.UltralightCounters : null;
            var resetAuth = tag.HasUltralightCounters();
            if (version is not null) mask |= 0x08;
            if (signature is not null) mask |= 0x10;
            if (counters is not null) mask |= 0x20;
            if (resetAuth) mask |= 0x40;
            if (mask != 0)
            {
                await SetMf0SlotConfigAsync(targetSlot, mask,
                    version: version, signature: signature,
                    counters: counters, resetTearing: true, resetAuthCount: resetAuth, ct: ct);
            }
            return;
        }

        if (card.Extra.UltralightVersion.Length == 8)
            await Mf0SetVersionDataAsync(card.Extra.UltralightVersion, ct);
        if (card.Extra.UltralightSignature.Length == 32)
            await Mf0SetSignatureDataAsync(card.Extra.UltralightSignature, ct);
        for (var i = 0; i < card.Extra.UltralightCounters.Count; i++)
            await Mf0SetCounterAsync(i, card.Extra.UltralightCounters[i], resetTearing: true, ct);
        if (tag.HasUltralightCounters())
            await Mf0ResetAuthCountAsync(ct);
    }

    // ---- Save a slot back to the library -------------------------------

    /// <summary>
    /// Reads what <paramref name="slot"/> emulates on <paramref name="sense"/>
    /// into a <see cref="CardSave"/>: identity + memory for HF, the emulator
    /// ID for LF. Emulator data commands act on the active slot, so the slot
    /// is activated for the read and the previously active slot restored.
    /// </summary>
    public async Task<CardSave> ReadCardFromSlotAsync(
        SlotInfo slot, TagSenseType sense,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default)
    {
        var tag = sense == TagSenseType.Hf ? slot.HfType : slot.LfType;
        if (tag == TagSpecificType.Undefined)
            throw new InvalidOperationException(string.Format(Strings.Device_SlotHasNoCard, slot.Index, sense));

        if (await SupportsSlotReadAsync(sense, tag, ct))
            return await ReadCardCoreAsync(slot, sense, slot1Based: slot.Index, progress, ct);

        var previous = await GetActiveSlotAsync(ct);
        var completed = false;
        try
        {
            if (previous != slot.Index) await SetActiveSlotAsync(slot.Index, ct);
            var card = await ReadActiveSlotCardAsync(slot, sense, progress, ct);
            completed = true;
            return card;
        }
        finally
        {
            if (previous != slot.Index && previous is >= 1 and <= 8)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await SetActiveSlotAsync(previous, cleanup.Token); }
                catch when (!completed) { /* Preserve the original read failure. */ }
            }
        }
    }

    /// <summary>Reads the card currently emulated on <paramref name="sense"/> in the already-active slot.</summary>
    public Task<CardSave> ReadActiveSlotCardAsync(
        SlotInfo slot, TagSenseType sense,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default) =>
        ReadCardCoreAsync(slot, sense, slot1Based: null, progress, ct);

    private async Task<CardSave> ReadCardCoreAsync(
        SlotInfo slot, TagSenseType sense, int? slot1Based,
        IProgress<MifareProgress>? progress,
        CancellationToken ct)
    {
        var tag = sense == TagSenseType.Hf ? slot.HfType : slot.LfType;
        if (tag == TagSpecificType.Undefined)
            throw new InvalidOperationException(string.Format(Strings.Device_SlotHasNoCard, slot.Index, sense));
        var nick = sense == TagSenseType.Hf ? slot.HfNick : slot.LfNick;

        var card = new CardSave { Tag = tag };
        if (sense == TagSenseType.Lf)
        {
            card.Uid = slot1Based is { } s
                ? await GetLfEmulatorIdAsync(s, tag, ct)
                : await GetLfEmulatorIdAsync(tag, ct);
        }
        else
        {
            if (slot1Based is { } s)
            {
                var antiColl = await conn.SendExpectAsync(Command.Hf14aGetSlotAntiColl, Status.Success, [(byte)(s - 1)], ct: ct);
                DecodeHf14aAntiColl(antiColl.Data, card);
            }
            else
            {
                await ReadHf14aAntiCollAsync(card, ct);
            }
            if (tag.IsMifareClassic())
            {
                card.Data = await ReadMf1BlocksAsync(tag.MifareClassicBlocks(), progress, ct, slot1Based);
                try
                {
                    if (slot1Based is { } sMfc)
                    {
                        var cfg = await GetMf1SlotEmulatorConfigAsync(sMfc, ct);
                        card.Extra.MifareInfo = new(MifareClassic.FromSlotTagType(tag),
                            cfg.Prng ?? MifareClassicPrngType.Weak,
                            cfg.Prng == MifareClassicPrngType.Static ? cfg.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce : null,
                            null);
                    }
                    else
                    {
                        var caps = await GetCapabilitiesAsync(ct);
                        if (caps.Count == 0 || caps.Contains((ushort)Command.Mf1GetPrngType))
                        {
                            var prng = await GetMf1PrngConfigAsync(ct);
                            card.Extra.MifareInfo = new(MifareClassic.FromSlotTagType(tag), prng.Type,
                                prng.Type == MifareClassicPrngType.Static ? prng.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce : null, null);
                        }
                    }
                }
                catch (ChameleonException) { /* legacy firmware without PRNG settings */ }
            }
            else if (tag.IsUltralight())
            {
                await ReadUltralightAsync(card, tag, progress, ct, slot1Based);
            }
        }
        card.Name = !string.IsNullOrWhiteSpace(nick)
            ? nick
            : card.Uid.Length > 0 ? $"{tag.DisplayName()} {Hex.Compact(card.Uid)}" : tag.DisplayName();
        if ((sense == TagSenseType.Hf ? slot.HfColor : slot.LfColor) is { } color)
            card.Color = SlotColors.SnapToPalette(color);
        return card;
    }

    /// <summary>The UID (HF) or ID (LF) the active slot emulates for <paramref name="type"/>; empty when it can't be read.</summary>
    public async Task<byte[]> ReadSlotUidAsync(TagSpecificType type, CancellationToken ct = default)
    {
        switch (type.SenseType())
        {
            case TagSenseType.Hf:
                var card = new CardSave { Tag = type };
                await ReadHf14aAntiCollAsync(card, ct);
                return card.Uid;
            case TagSenseType.Lf:
                try { return await GetLfEmulatorIdAsync(type, ct); }
                catch (NotSupportedException) { return []; }
            default:
                return [];
        }
    }

    // ---- Whole slots (moving content between slots) ---------------------

    /// <summary>
    /// Reads the emulator settings of the slot's HF card (MIFARE Classic or Ultralight / NTAG);
    /// none for other types or an empty / disabled HF side. The slot is activated for the
    /// read and the previously active slot restored.
    /// </summary>
    public async Task<SlotEmulatorSettings> ReadEmulatorSettingsAsync(SlotInfo slot, CancellationToken ct = default)
    {
        var mfc = slot.HfType.IsMifareClassic();
        var ul = slot.HfType.IsUltralight();
        if (!mfc && !ul) return SlotEmulatorSettings.None;

        if (mfc && await HasCommandAsync(Command.Mf1GetSlotEmulatorConfig, ct))
            return new SlotEmulatorSettings(await GetMf1SlotEmulatorConfigAsync(slot.Index, ct), null);
        if (ul && await HasCommandAsync(Command.Mf0NtagGetSlotEmulatorConfig, ct))
            return new SlotEmulatorSettings(null, (await GetMf0SlotInfoAsync(slot.Index, ct)).Settings);

        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot.Index) await SetActiveSlotAsync(slot.Index, ct);
        try
        {
            if (mfc)
            {
                Mf1EmulatorConfig cfg;
                try { cfg = await GetMf1EmulatorConfigAsync(ct); }
                catch (ChameleonException ex) when (ex.IsUnsupportedCommand)
                {
                    cfg = new Mf1EmulatorConfig(false, false, false, false, EmulatorWriteMode.Normal);
                }
                MifareClassicPrngType? prng = null;
                uint? staticNonce = null;
                bool? fieldOff = null;
                try
                {
                    var config = await GetMf1PrngConfigAsync(ct);
                    prng = config.Type;
                    staticNonce = config.StaticNonce;
                }
                catch (ChameleonException) { /* older firmware */ }
                try { fieldOff = await GetMf1FieldOffDoResetAsync(ct); } catch (ChameleonException) { /* older firmware */ }
                return new SlotEmulatorSettings(
                    new Mf1EmulatorSettings(cfg.Gen1a, cfg.Gen2, cfg.BlockAntiColl, cfg.Detection, cfg.WriteMode, prng, fieldOff, staticNonce),
                    null);
            }

            var uid = false;
            try { uid = await GetMf0UidMagicModeAsync(ct); }
            catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { /* older firmware */ }
            var mode = EmulatorWriteMode.Normal;
            try { mode = await GetMf0WriteModeAsync(ct); }
            catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { /* older firmware */ }
            bool? detection = null;
            try { detection = await GetMf0DetectionEnableAsync(ct); } catch (ChameleonException) { /* older firmware */ }
            return new SlotEmulatorSettings(null, new Mf0EmulatorSettings(uid, mode, detection));
        }
        finally
        {
            if (previous != slot.Index && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, ct);
        }
    }

    /// <summary>
    /// Applies card/slot PRNG settings on firmware that supports them; older ChameLab firmware
    /// falls back to the PRNG type alone, and stock firmware leaves them untouched.
    /// </summary>
    private async Task TryApplyMf1PrngAsync(MifareClassicPrngType prng, uint? staticNonce, CancellationToken ct)
    {
        if (_capabilities is { Count: > 0 } caps && !caps.Contains((ushort)Command.Mf1SetPrngType))
            return;
        try
        {
            await SetMf1PrngConfigAsync(prng, staticNonce, ct);
        }
        catch (NotSupportedException)
        {
            try { await SetMf1PrngTypeAsync(prng, ct); }
            catch (ChameleonException ex) when (ex.Status is Status.InvalidCmd or Status.NotImplemented) { }
        }
        catch (ChameleonException ex) when (ex.Status is Status.InvalidCmd or Status.NotImplemented) { }
    }

    /// <summary>
    /// Applies emulator settings to the active slot (the one its HF card is in); settings the
    /// firmware couldn't report are left alone. Not persisted until <see cref="SaveSlotConfigAsync"/>.
    /// </summary>
    public async Task ApplyEmulatorSettingsAsync(SlotEmulatorSettings settings, CancellationToken ct = default)
    {
        if (settings.Mf1 is { } m)
        {
            try { await SetMf1Gen1aModeAsync(m.Gen1a, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            try { await SetMf1Gen2ModeAsync(m.Gen2, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            try { await SetMf1BlockAntiCollModeAsync(m.BlockAntiColl, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            // The firmware clears the collection on every SET, even if the flag is unchanged.
            try
            {
                if (await GetMf1DetectionEnableAsync(ct) != m.Detection)
                    await SetMf1DetectionEnableAsync(m.Detection, ct);
            }
            catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            try { await SetMf1WriteModeAsync(m.WriteMode, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            if (m.FieldOffReset is { } reset)
                try { await SetMf1FieldOffDoResetAsync(reset, ct); } catch (ChameleonException) { }
            if (m.Prng is { } prng)
                await TryApplyMf1PrngAsync(prng,
                    prng == MifareClassicPrngType.Static ? m.StaticNonce : null, ct);
        }
        if (settings.Mf0 is { } u)
        {
            try { await SetMf0UidMagicModeAsync(u.UidMagic, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            try { await SetMf0WriteModeAsync(u.WriteMode, ct); } catch (ChameleonException ex) when (ex.IsUnsupportedCommand) { }
            if (u.Detection is { } detection)
                try
                {
                    if (await GetMf0DetectionEnableAsync(ct) != detection)
                        await SetMf0DetectionEnableAsync(detection, ct);
                }
                catch (ChameleonException) { }
        }
    }

    /// <summary>Reads everything a slot holds (both cards with their nick, LED color and enable flag, and the emulator settings).</summary>
    public async Task<SlotContent> ReadSlotContentAsync(
        SlotInfo slot, IProgress<MifareProgress>? progress = null, CancellationToken ct = default)
    {
        async Task<SlotSide?> Side(TagSenseType sense)
        {
            var (type, nick, color, enabled, colorMode) = sense == TagSenseType.Hf
                ? (slot.HfType, slot.HfNick, slot.HfColor, slot.HfEnabled, slot.HfColorMode)
                : (slot.LfType, slot.LfNick, slot.LfColor, slot.LfEnabled, slot.LfColorMode);
            if (type == TagSpecificType.Undefined) return null;
            var card = await ReadCardFromSlotAsync(slot, sense, progress, ct);
            return new SlotSide(card, nick, color, enabled, colorMode);
        }

        var hf = await Side(TagSenseType.Hf);
        var lf = await Side(TagSenseType.Lf);
        var emulator = await ReadEmulatorSettingsAsync(slot, ct);
        LfCardCycle? cycle = null;
        if (LfCycleCard.CanCycle(slot.LfType) &&
            (await GetCapabilitiesAsync(ct)).Contains((ushort)Command.LfGetAllCycles))
        {
            cycle = (await GetAllLfCyclesAsync(ct))[slot.Index - 1];
        }
        var hfProfiles = await GetHfProfilesAsync(slot.Index, ct);
        if (hfProfiles?.Emulator is { } shared) emulator = shared;
        var lfProfiles = await GetLfProfilesAsync(slot.Index, ct);
        return new SlotContent(slot.Index, hf, lf, emulator, cycle, hfProfiles, lfProfiles);
    }

    /// <summary>
    /// Replaces what <paramref name="slot1Based"/> holds with <paramref name="content"/> (read from
    /// another slot): each card is uploaded with its own nick, LED color and enable flag, an empty
    /// side is cleared, and the HF emulator settings follow the card. Saves to flash; the slot is
    /// left active.
    /// </summary>
    public async Task WriteSlotContentAsync(
        int slot1Based, SlotContent content, IProgress<MifareProgress>? progress = null, CancellationToken ct = default)
    {
        var capabilities = await GetCapabilitiesAsync(ct);
        if (content.HfProfiles is not null || content.LfProfiles is not null || capabilities.Contains((ushort)Command.HfSelectProfile))
        {
            if (content.HfProfiles is { Cards.Length: > 0 } && !capabilities.Contains((ushort)Command.HfSelectProfile) ||
                content.LfProfiles is { Cards.Length: > 0 } && !capabilities.Contains((ushort)Command.LfSelectProfile))
                throw new NotSupportedException(Strings.Profiles_Unsupported);
            await DeviceBackupService.WriteSlotForImportAsync(this, capabilities, slot1Based, content, ct);
            return;
        }
        foreach (var (sense, side) in new[] { (TagSenseType.Hf, content.Hf), (TagSenseType.Lf, content.Lf) })
        {
            if (side is null)
            {
                try { await DeleteSlotSenseTypeAsync(slot1Based, sense, ct); }
                catch (ChameleonException) { /* already empty */ }
                continue;
            }

            await LoadCardToSlotAsync(side.Card, slot1Based, progress, ct);
            // The upload names and colors the slot after the card; put back what the slot had.
            if (string.IsNullOrEmpty(side.Nick))
                try { await DeleteSlotNickAsync(slot1Based, sense, ct); } catch (ChameleonException) { }
            else
                await SetSlotNickAsync(slot1Based, sense, side.Nick, ct);
            try
            {
                if (side.ColorMode is { } mode)
                    await SetSlotColorModeAsync(slot1Based, sense, mode, side.Color, ct);
                else
                    await SetSlotColorAsync(slot1Based, sense, side.Color, ct);
            }
            catch (ChameleonException) { /* older firmware: no per-card LED colors */ }
            if (!side.Enabled) await SetSlotEnableAsync(slot1Based, sense, enabled: false, ct);
        }

        if (content.Hf is not null && content.Emulator != SlotEmulatorSettings.None)
            await ApplyEmulatorSettingsAsync(slot1Based, content.Emulator, ct);
        if (content.Lf is not null && content.LfCycle is { } cycle)
            await SetLfCycleAsync(slot1Based, cycle, ct);
        await SaveSlotConfigAsync(ct);
    }

    /// <summary>Reads the ID emulated by the active LF slot.</summary>
    public async Task<byte[]> GetLfEmulatorIdAsync(TagSpecificType type, CancellationToken ct = default)
    {
        if (type is TagSpecificType.Indala or TagSpecificType.Paradox)
        {
            if (!await HasCommandAsync(Command.LfGetSlotEmuId, ct))
                throw new NotSupportedException(string.Format(Strings.Device_CannotReadFromSlot, type.DisplayName()));
            return await GetLfEmulatorIdAsync(await GetActiveSlotAsync(ct), type, ct);
        }
        var cmd = type switch
        {
            _ when type.IsEm410x() => Command.Em410xGetEmuId,
            TagSpecificType.HidProx => Command.HidProxGetEmuId,
            TagSpecificType.IoProx => Command.IoProxGetEmuId,
            TagSpecificType.Viking => Command.VikingGetEmuId,
            TagSpecificType.Pac => Command.PacGetEmuId,
            TagSpecificType.Jablotron => Command.JablotronGetEmuId,
            TagSpecificType.Idteck => Command.IdteckGetEmuId,
            TagSpecificType.FarpointePyramid => Command.PyramidGetEmuId,
            _ => throw new NotSupportedException(string.Format(Strings.Device_CannotReadFromSlot, type.DisplayName())),
        };
        var f = await conn.SendExpectAsync(cmd, Status.Success, ct: ct);
        // Newer firmware answers EM410x as type[2] | id (7 or 15 bytes); legacy v2.0.0 firmware answers bare id (5 bytes).
        if (type.IsEm410x())
        {
            var expectedLen = type.LfIdLength();
            if (f.Data.Length == expectedLen + 2) return f.Data[2..];
            if (f.Data.Length == expectedLen) return f.Data;
            return f.Data.Length > 2 ? f.Data[2..] : f.Data;
        }
        return f.Data;
    }

    /// <summary>Identity currently emulated by the active HF slot. Caller owns the slot lock.</summary>
    public async Task<Hf14aTag> GetHf14aEmulatorIdentityAsync(CancellationToken ct = default)
    {
        var card = new CardSave();
        await ReadHf14aAntiCollAsync(card, ct);
        return new Hf14aTag(card.Uid, card.Atqa, card.Sak, card.Ats);
    }

    private async Task ReadHf14aAntiCollAsync(CardSave card, CancellationToken ct)
    {
        // uidlen[1]|uid[uidlen]|atqa[2]|sak[1]|atslen[1]|ats[atslen]
        var d = (await conn.SendExpectAsync(Command.Hf14aGetAntiCollData, Status.Success, ct: ct)).Data;
        DecodeHf14aAntiColl(d, card);
    }

    private async Task<List<byte[]>> ReadMf1BlocksAsync(
        int total, IProgress<MifareProgress>? progress, CancellationToken ct, int? slot1Based = null)
    {
        const int blocksPerFrame = 16;
        var blocks = new List<byte[]>(total);
        for (var start = 0; start < total; start += blocksPerFrame)
        {
            var count = Math.Min(blocksPerFrame, total - start);
            var data = slot1Based is { } s
                ? await Mf1ReadSlotEmuBlockDataAsync(s, start, count, ct)
                : await Mf1ReadEmuBlockDataAsync(start, count, ct);
            for (var i = 0; i < count; i++)
                blocks.Add(data.Length >= (i + 1) * 16 ? data[(i * 16)..((i + 1) * 16)] : new byte[16]);
            progress?.Report(new MifareProgress(start + count, total, start + count));
        }
        return blocks;
    }

    private async Task ReadUltralightAsync(
        CardSave card, TagSpecificType tag, IProgress<MifareProgress>? progress, CancellationToken ct, int? slot1Based = null)
    {
        var total = tag.UltralightPages();
        Mf0SlotInfo? slotInfo = null;
        if (slot1Based is { } targetSlot)
        {
            slotInfo = await GetMf0SlotInfoAsync(targetSlot, ct);
            if (slotInfo.NrPages > 0) total = slotInfo.NrPages;
        }
        else
        {
            try
            {
                var count = await conn.SendExpectAsync(Command.Mf0NtagGetPageCount, Status.Success, ct: ct);
                if (count.Data.Length > 0 && count.Data[0] > 0) total = count.Data[0];
            }
            catch (ChameleonException) { /* fall back to the nominal page count */ }
        }

        const int pagesPerFrame = 16;
        for (var page = 0; page < total; page += pagesPerFrame)
        {
            var n = Math.Min(pagesPerFrame, total - page);
            byte[] data;
            try
            {
                data = slot1Based is { } s
                    ? await Mf0ReadSlotEmuPagesAsync(s, page, n, ct)
                    : (await conn.SendExpectAsync(Command.Mf0NtagReadEmuPageData, Status.Success,
                        [(byte)page, (byte)n], timeoutMs: 5000, ct: ct)).Data;
            }
            catch (ChameleonException ex) when (slot1Based is null && ex.IsUnsupportedCommand)
            {
                // Older firmware without MF0/NTAG emulator page read: keep nominal empty pages.
                for (var p = page; p < total; p++) card.Data.Add(new byte[4]);
                break;
            }
            for (var i = 0; i < n; i++)
                card.Data.Add(data.Length >= (i + 1) * 4 ? data[(i * 4)..((i + 1) * 4)] : new byte[4]);
            progress?.Report(new MifareProgress(page + n, total, page + n));
        }

        if (slotInfo is not null)
        {
            if (slotInfo.Version.Length == 8) card.Extra.UltralightVersion = slotInfo.Version;
            if (slotInfo.Signature.Length == 32) card.Extra.UltralightSignature = slotInfo.Signature;
            if (tag is TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21
                or TagSpecificType.Ntag213 or TagSpecificType.Ntag215 or TagSpecificType.Ntag216)
            {
                card.Extra.UltralightCounters.AddRange(slotInfo.Counters);
            }
            return;
        }

        // Version / signature / counters exist only on some types; the firmware
        // answers INVALID_SLOT_TYPE for the rest.
        var version = await conn.SendAsync(Command.Mf0NtagGetVersionData, ct: ct);
        if (version.Status == Status.Success && version.Data.Length == 8)
            card.Extra.UltralightVersion = version.Data;
        var signature = await conn.SendAsync(Command.Mf0NtagGetSignatureData, ct: ct);
        if (signature.Status == Status.Success && signature.Data.Length == 32)
            card.Extra.UltralightSignature = signature.Data;
        // NTAG 210/212 only carry an internal auth-attempt slot, not an external NFC counter.
        if (tag is TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21
            or TagSpecificType.Ntag213 or TagSpecificType.Ntag215 or TagSpecificType.Ntag216)
        {
            for (var i = 0; i < 3; i++)
            {
                var ctr = await conn.SendAsync(Command.Mf0NtagGetCounterData, [(byte)i], ct: ct);
                if (ctr.Status != Status.Success || ctr.Data.Length < 3) break;
                card.Extra.UltralightCounters.Add(ctr.Data[0] | (ctr.Data[1] << 8) | (ctr.Data[2] << 16));
            }
        }
    }

    // ---- Ultralight / NTAG dump ---------------------------------------

    /// <summary>
    /// Reads an Ultralight / NTAG card on the reader into a <see cref="CardSave"/>: the model
    /// from GET_VERSION (or the Ultralight C AUTHENTICATE probe), every page it shows, the
    /// originality signature and the one-way counters. Mirrors the reference client's
    /// <c>hf mfu dump</c>. Per-page states go to <paramref name="pages"/> (first a Pending tick
    /// covering the whole card, so a listener can size itself).
    /// </summary>
    /// <param name="key">
    /// Optional key for protected pages: the 4-byte PWD of Ultralight EV1 / NTAG21x, or the
    /// 16-byte Ultralight C 3DES key (cipher order). A rejected key is not tried again, since
    /// failed attempts count towards the card's AUTHLIM. An accepted PWD and its PACK (or the
    /// Ultralight C key) are put into the dump, where the card itself only shows zeros.
    /// </param>
    /// <param name="knownPassword">The remembered PWD for a UID, presented when no <paramref name="key"/> is given.</param>
    public async Task<UltralightDumpResult> DumpUltralightAsync(
        byte[]? key = null,
        IProgress<MifareProgress>? progress = null,
        CancellationToken ct = default,
        IProgress<MifareBlockProgress>? pages = null,
        Func<byte[], byte[]?>? knownPassword = null,
        Func<byte[], Task<byte[]?>>? knownPasswordAsync = null,
        bool readerModeReady = false)
    {
        if (key is { Length: 0 }) key = null;
        if (key is { Length: not (4 or 16) })
            throw new ArgumentException(Strings.Device_UlKeyLength);

        if (!readerModeReady) await SetDeviceModeAsync(DeviceMode.Reader, ct);
        try
        {
            var tags = await Hf14aScanAsync(ct);
            if (tags.Count == 0)
                throw new ChameleonException(Strings.Recovery_NoHfTag, Status.HfTagNo);
            var tag = tags[0];
            if (tag.Sak != 0x00)
                throw new ChameleonException(string.Format(Strings.Device_NotUltralight, tag.Sak), Status.HfTagNo);
            var knownKeyUsed = false;
            var resolvedKnown = knownPasswordAsync is not null
                ? await knownPasswordAsync(tag.Uid).ConfigureAwait(false)
                : knownPassword?.Invoke(tag.Uid);
            if (key is null && resolvedKnown is { Length: 4 } known)
            {
                key = known;
                knownKeyUsed = true;
            }

            var (type, version) = await IdentifyUltralightCoreAsync(ct);

            // An unknown model is read until the card stops answering.
            var total = type?.UltralightPages() ?? 256;
            var data = new byte[total][];
            for (var i = 0; i < total; i++) data[i] = [];
            pages?.Report(new MifareBlockProgress(0, total, MifareBlockState.Pending));

            bool? keyAccepted = key is null ? null : false;
            byte[]? pwd = null, pack = null;
            var readDone = false;
            var keyNotNeeded = false;

            if (key is { Length: 16 } && type == TagSpecificType.Mf0Icu2)
            {
                // The firmware authenticates and reads in one command; it stops before the key pages.
                pages?.Report(new MifareBlockProgress(0, total, MifareBlockState.Reading));
                await FieldOffAsync(ct);
                var req = new byte[18];
                key.CopyTo(req, 0);
                req[17] = (byte)total;
                var f = await conn.SendAsync(Command.Mf0UlcRead, req, timeoutMs: 4000, ct: ct);
                if (f.Status == Status.HfTagOk && f.Data.Length >= 4)
                {
                    keyAccepted = readDone = true;
                    for (var p = 0; p < f.Data.Length / 4 && p < total; p++)
                        data[p] = f.Data[(p * 4)..((p + 1) * 4)];
                    // The key pages hold each 8-byte half of the key reversed.
                    for (var i = 0; i < 16; i++)
                    {
                        var p = CardTags.UlcFirstKeyPage + i / 4;
                        if (data[p].Length == 0) data[p] = new byte[4];
                        data[p][i % 4] = key[(i < 8 ? 7 : 23) - i];
                    }
                }
                else pages?.Report(new MifareBlockProgress(0, total, MifareBlockState.Pending));
            }
            else if (key is { Length: 4 } && version.Length == 8)
            {
                // A wrong PWD_AUTH counts towards AUTHLIM even on an open card, so the password
                // is presented only when the card's configuration asks for it.
                if (await UltralightNeedsPasswordAsync(type, ct))
                {
                    // PWD_AUTH answers the 2-byte PACK; it is presented again after every reselect.
                    var r = await UltralightCommandAsync(PwdAuth(key), ct);
                    if (r.Length == 2) { keyAccepted = true; pwd = key; pack = r; }
                }
                else
                {
                    keyAccepted = null;
                    keyNotNeeded = true;
                }
            }

            int? lockedFrom = null;
            var cardLost = false;
            var live = false; // the card answered the last READ, so it is still selected (and authenticated)
            for (var page = 0; page < total && !readDone;)
            {
                ct.ThrowIfCancellationRequested();
                var n = Math.Min(4, total - page);
                pages?.Report(new MifareBlockProgress(page, n, MifareBlockState.Reading));

                // READ returns four pages (wrapping at the end of memory). The card refuses it from
                // the first password-protected page on, and Ultralight C never shows its key pages.
                var r = await UltralightReadAsync(page, live, pwd, ct);
                live = r is not null;
                if (r is null)
                {
                    lockedFrom = page;
                    // A card still answering page 0 refused this one (the password, or the end of an
                    // unknown model's memory); one that doesn't has left the field.
                    cardLost = await UltralightReadAsync(0, false, pwd, ct) is null;
                    break;
                }
                for (var i = 0; i < n; i++) data[page + i] = r[(i * 4)..((i + 1) * 4)];
                pages?.Report(new MifareBlockProgress(page, n, MifareBlockState.Read));
                page += n;
                progress?.Report(new MifareProgress(Math.Min(page, total), total, page));
            }

            if (type is null)
            {
                // Unknown model: the first refused page is the end of memory. READ wraps at the end,
                // so a refusal only shows the end to within four pages; the pages just before it
                // are tried one by one, and the wrapped copies of page 0 on are dropped.
                total = lockedFrom ?? total;
                if (lockedFrom is > 0 && !cardLost)
                {
                    for (var p = Math.Max(0, total - 3); p < total; p++)
                    {
                        if (await UltralightReadAsync(p, false, pwd, ct) is null) { total = p; break; }
                    }
                }
                data = data[..total];
                type = CardTags.UltralightForUnknownVersion(version, total);
            }

            // PWD and PACK always read back as zeros; put the accepted ones in so a clone answers alike.
            if (pwd is not null && pack is not null && type.Value.UltralightCfg0Page() is > 0 and var cfg0
                && data[cfg0 + 3].Length == 4)
            {
                data[cfg0 + 2] = (byte[])pwd.Clone();
                data[cfg0 + 3] = [pack[0], pack[1], data[cfg0 + 3][2], data[cfg0 + 3][3]];
            }

            var read = Array.FindAll(data, d => d.Length > 0).Length;
            var firstMissing = Array.FindIndex(data, d => d.Length == 0);
            lockedFrom = firstMissing >= 0 ? firstMissing : null;
            pages?.Report(new MifareBlockProgress(0, total, MifareBlockState.Pending));
            if (read > 0) pages?.Report(new MifareBlockProgress(0, firstMissing >= 0 ? firstMissing : total, MifareBlockState.Read));
            if (firstMissing >= 0)
                pages?.Report(new MifareBlockProgress(firstMissing, total - firstMissing,
                    cardLost ? MifareBlockState.ReadError : MifareBlockState.NoKey));
            progress?.Report(new MifareProgress(total, total, read));

            var card = new CardSave
            {
                Name = $"{type.Value.DisplayName()} {tag.UidHex}",
                Tag = type.Value,
                Uid = tag.Uid,
                Sak = tag.Sak,
                Atqa = tag.Atqa,
                Ats = tag.Ats,
                Data = [.. data],
            };
            card.Extra.UltralightPasswordKnown = pwd is not null && pack is not null
                && type.Value.UltralightCfg0Page() is > 0 and var passwordCfg0 && data[passwordCfg0 + 3].Length == 4;

            if (version.Length == 8)
            {
                card.Extra.UltralightVersion = version;
                var sig = await UltralightCommandAsync([0x3C, 0x00], ct);
                if (sig.Length == 32) card.Extra.UltralightSignature = sig;

                // READ_CNT: EV1 has counters 0-2; NTAG213/215/216 one NFC counter at address 2,
                // which the card may keep behind the password.
                var counters = type.Value switch
                {
                    TagSpecificType.Mf0Ul11 or TagSpecificType.Mf0Ul21 => new byte[] { 0, 1, 2 },
                    TagSpecificType.Ntag213 or TagSpecificType.Ntag215 or TagSpecificType.Ntag216 => new byte[] { 2 },
                    _ => Array.Empty<byte>(),
                };
                foreach (var index in counters)
                {
                    var c = await UltralightCommandAsync([0x39, index], ct, pwd: pwd);
                    if (c.Length < 3) break;
                    card.Extra.UltralightCounters.Add(c[0] | (c[1] << 8) | (c[2] << 16));
                }
            }

            return new UltralightDumpResult(card, read, total, lockedFrom, keyAccepted, pack, keyNotNeeded, cardLost,
                pwd, knownKeyUsed);
        }
        finally
        {
            await FieldOffAsync(CancellationToken.None);
        }
    }

    /// <summary>
    /// Whether reading an Ultralight EV1 / NTAG21x card needs its password: its configuration
    /// pages are refused, PROT keeps the pages from AUTH0 on from being read, or the NTAG's NFC
    /// counter is password-protected. True for a model without known configuration pages.
    /// </summary>
    private async Task<bool> UltralightNeedsPasswordAsync(TagSpecificType? type, CancellationToken ct)
    {
        var cfg0 = type?.UltralightCfg0Page() ?? -1;
        if (cfg0 <= 0) return true;
        var cfg = await UltralightReadAsync(cfg0, false, null, ct);
        if (cfg is null) return true;
        var access = cfg[4];
        return (cfg[3] < type!.Value.UltralightPages() && (access & UltralightProtection.AccessProt) != 0)
            || (type is TagSpecificType.Ntag213 or TagSpecificType.Ntag215 or TagSpecificType.Ntag216
                && (access & UltralightProtection.AccessNfcCounterPwd) != 0);
    }

    /// <summary>
    /// Exact Ultralight / NTAG model of the card on the reader (the SAK alone can't tell them
    /// apart); null when the card answers GET_VERSION with an unknown model.
    /// </summary>
    public async Task<TagSpecificType?> IdentifyUltralightAsync(CancellationToken ct = default)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        try { return (await IdentifyUltralightCoreAsync(ct)).Type; }
        finally { await FieldOffAsync(CancellationToken.None); }
    }

    /// <summary>The model from GET_VERSION or, without it, the Ultralight C AUTHENTICATE probe; plus the version bytes (empty without).</summary>
    private async Task<(TagSpecificType? Type, byte[] Version)> IdentifyUltralightCoreAsync(CancellationToken ct)
    {
        // GET_VERSION is answered by Ultralight EV1 and NTAG21x; storage size is byte 6.
        var version = await UltralightCommandAsync([0x60], ct);
        if (version.Length == 8) return (CardTags.UltralightFromVersion(version), version);
        // No GET_VERSION: Ultralight C answers the first 3DES AUTHENTICATE step, Ultralight does not.
        var auth = await UltralightCommandAsync([0x1A, 0x00], ct);
        return (auth.Length > 0 ? TagSpecificType.Mf0Icu2 : TagSpecificType.Mf0Icu1, []);
    }

    // ---- Ultralight / NTAG write --------------------------------------

    /// <summary>
    /// Writes the user pages of a saved Ultralight / NTAG card onto the card on the reader with
    /// the standard WRITE command. The UID pages, lock bytes, capability container / OTP and the
    /// configuration pages are left untouched, so a write can never lock or misconfigure the card.
    /// Returns the pages the card refused. Per-page states go to <paramref name="pages"/>
    /// (first a Pending tick covering every page of the card, so a listener can size itself).
    /// </summary>
    /// <param name="pwd">Optional 4-byte PWD of the target card when its pages are write-protected.</param>
    /// <param name="protection">
    /// Password settings to put on the target card after the user pages: PWD and PACK first, then
    /// PROT / AUTHLIM and AUTH0 last, so the card is never protected by a password not yet set.
    /// The other configuration bits of the target stay as they are; a card whose configuration
    /// is locked (CFGLCK) is refused.
    /// </param>
    /// <param name="knownPassword">
    /// The remembered PWD for the target's UID: tried when the card refuses <paramref name="pwd"/>, or when none is given.
    /// </param>
    /// <param name="passwordConfirmed">
    /// Called with the target's UID and its password once the card accepts one, and again once a new one is set.
    /// </param>
    public async Task<IReadOnlyList<int>> WriteUltralightUserPagesAsync(
        CardSave card, byte[]? pwd = null,
        IProgress<MifareProgress>? progress = null, CancellationToken ct = default,
        IProgress<MifareBlockProgress>? pages = null, UltralightProtection? protection = null,
        Func<byte[], byte[]?>? knownPassword = null, Action<byte[], byte[]>? passwordConfirmed = null,
        Func<byte[], Task<byte[]?>>? knownPasswordAsync = null)
    {
        if (pwd is { Length: 0 }) pwd = null;
        if (pwd is { Length: not 4 })
            throw new ArgumentException(Strings.Device_PasswordLength);
        if (protection is not null && (protection.Pwd.Length != 4 || protection.Pack.Length != 2))
            throw new ArgumentException(Strings.Device_NewPasswordLength);

        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await Hf14aScanAsync(ct);
        if (tags.Count == 0)
            throw new ChameleonException(Strings.Recovery_NoHfTag, Status.HfTagNo);
        if (tags[0].Sak != 0x00)
            throw new ChameleonException(string.Format(Strings.Device_NotUltralight, tags[0].Sak), Status.HfTagNo);

        var (first, end) = (4, card.Tag.UltralightUserEnd());
        var targets = Enumerable.Range(first, Math.Max(0, Math.Min(end, card.Data.Count) - first))
            .Where(p => card.Data[p].Length == 4)
            .ToList();

        var failed = new List<int>();
        var written = 0;
        try
        {
            // The configuration pages sit at the end of the target's memory, so its model decides where.
            var cfg0 = -1;
            var size = Math.Max(card.Tag.UltralightPages(), card.Data.Count);
            if (protection is not null)
            {
                var (type, _) = await IdentifyUltralightCoreAsync(ct);
                cfg0 = type?.UltralightCfg0Page() ?? -1;
                if (cfg0 <= 0)
                    throw new ChameleonException(
                        string.Format(Strings.Device_NoPasswordToSet, type?.DisplayName() ?? Strings.Device_UnknownModel), Status.HfTagNo);
                size = Math.Max(size, type!.Value.UltralightPages());
            }
            pages?.Report(new MifareBlockProgress(0, size, MifareBlockState.Pending));
            var total = targets.Count + (protection is null ? 0 : 4);

            // The card's remembered password stands in for a refused one, or for none given.
            var uid = tags[0].Uid;
            var resolvedKnown = knownPasswordAsync is not null
                ? await knownPasswordAsync(uid).ConfigureAwait(false)
                : knownPassword?.Invoke(uid);
            var remembered = resolvedKnown is { Length: 4 } known ? known : null;
            if (pwd is not null && !await UltralightPwdAuthAsync(pwd, ct))
            {
                if (remembered is null || remembered.AsSpan().SequenceEqual(pwd) || !await UltralightPwdAuthAsync(remembered, ct))
                    throw new ChameleonException(remembered is null
                        ? Strings.Device_PasswordRejected
                        : Strings.Device_PasswordsRejected, Status.HfTagNo);
                pwd = remembered;
            }
            else if (pwd is null && remembered is not null && await UltralightPwdAuthAsync(remembered, ct))
                pwd = remembered;
            if (pwd is not null) passwordConfirmed?.Invoke(uid, pwd);

            var live = pwd is not null; // still selected (and authenticated) after PWD_AUTH
            for (var i = 0; i < targets.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var page = targets[i];
                pages?.Report(new MifareBlockProgress(page, 1, MifareBlockState.Reading));
                var ok = await UltralightWritePageAsync(page, card.Data[page], live, pwd, ct);
                live = ok;
                if (ok) written++; else failed.Add(page);
                pages?.Report(new MifareBlockProgress(page, 1, ok ? MifareBlockState.Read : MifareBlockState.ReadError));
                progress?.Report(new MifareProgress(i + 1, total, written));
            }

            if (protection is not null)
            {
                // Only on a complete write: a card protected over half-written pages is hard to fix.
                if (failed.Count > 0) return failed;
                ct.ThrowIfCancellationRequested();

                // CFG0, CFG1 and (as zeros) PWD / PACK, to keep the bits not being set.
                var cfg = await UltralightReadAsync(cfg0, live, pwd, ct)
                    ?? throw new ChameleonException(
                        Strings.Device_ConfigUnreadable,
                        Status.HfTagNo);
                live = true;
                if ((cfg[4] & UltralightProtection.AccessCfgLock) != 0)
                    throw new ChameleonException(Strings.Device_ConfigLocked, Status.HfTagNo);

                var steps = new (int Page, byte[] Data)[]
                {
                    (cfg0 + 2, protection.Pwd),
                    (cfg0 + 3, [protection.Pack[0], protection.Pack[1], cfg[14], cfg[15]]),
                    (cfg0 + 1, [protection.Access(cfg[4]), cfg[5], cfg[6], cfg[7]]),
                    (cfg0, [cfg[0], cfg[1], cfg[2], protection.Auth0]),
                };
                for (var i = 0; i < steps.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (page, data) = steps[i];
                    pages?.Report(new MifareBlockProgress(page, 1, MifareBlockState.Reading));
                    var ok = await UltralightWritePageAsync(page, data, live, pwd, ct);
                    live = ok;
                    // From the new PWD on, a reselect authenticates with it.
                    if (ok && i == 0)
                    {
                        if (pwd is not null) pwd = protection.Pwd;
                        passwordConfirmed?.Invoke(uid, protection.Pwd);
                    }
                    if (ok) written++; else failed.Add(page);
                    pages?.Report(new MifareBlockProgress(page, 1, ok ? MifareBlockState.Read : MifareBlockState.ReadError));
                    progress?.Report(new MifareProgress(targets.Count + i + 1, total, written));
                    if (!ok) break; // later steps would protect the card with settings only half written
                }
            }
        }
        finally
        {
            if (!conn.IsClosed) await FieldOffAsync(CancellationToken.None);
        }
        return failed;
    }

    /// <summary>WRITE (0xA2) of one page, retrying transient RF failures; true when the card ACKs.</summary>
    private async Task<bool> UltralightWritePageAsync(int page, byte[] data, bool live, byte[]? pwd, CancellationToken ct)
    {
        const RawOpt opt = RawOpt.WaitResponse | RawOpt.AppendCrc | RawOpt.KeepRfField;
        var cmd = new byte[] { 0xA2, (byte)page, data[0], data[1], data[2], data[3] };
        for (var i = 0; i < RfAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (!(live && i == 0))
                {
                    // Reselect (and present the password again) before retrying.
                    await FieldOffAsync(ct);
                    if (pwd is null)
                        await Hf14aRawAsync(opt | RawOpt.AutoSelect | RawOpt.CheckResponseCrc, [0x30, 0x00], ct: ct);
                    else if ((await Hf14aRawAsync(opt | RawOpt.AutoSelect | RawOpt.CheckResponseCrc, PwdAuth(pwd), ct: ct)).Length != 2)
                        continue;
                }
                // The 4-bit ACK comes without CRC.
                var r = await Hf14aRawAsync(opt, cmd, ct: ct);
                if (r.Length > 0 && (r[0] & 0x0f) == 0x0a) return true;
            }
            catch (Exception ex) when (IsRfFailure(ex)) { /* retry */ }
        }
        return false;
    }

    private static byte[] PwdAuth(byte[] pwd) => [0x1B, pwd[0], pwd[1], pwd[2], pwd[3]];

    /// <summary>PWD_AUTH after a reselect; true when the card answers a PACK and stays selected, authenticated.</summary>
    private async Task<bool> UltralightPwdAuthAsync(byte[] pwd, CancellationToken ct) =>
        (await UltralightCommandAsync(PwdAuth(pwd), ct)).Length == 2;

    /// <summary>
    /// Sends one Ultralight command and returns the reply without CRC; empty on NAK, CRC error
    /// or no answer. With <paramref name="reselect"/> the field is reset and the card selected
    /// first, since a NAK leaves it idle; otherwise the command goes to the card still selected.
    /// A <paramref name="pwd"/> is presented (PWD_AUTH) right after the reselect.
    /// </summary>
    private async Task<byte[]> UltralightCommandAsync(
        byte[] command, CancellationToken ct, bool reselect = true, byte[]? pwd = null)
    {
        const RawOpt opt = RawOpt.WaitResponse | RawOpt.AppendCrc | RawOpt.CheckResponseCrc | RawOpt.KeepRfField;
        try
        {
            if (!reselect) return await Hf14aRawAsync(opt, command, ct: ct);
            await FieldOffAsync(ct);
            if (pwd is null) return await Hf14aRawAsync(opt | RawOpt.AutoSelect, command, ct: ct);
            var pack = await Hf14aRawAsync(opt | RawOpt.AutoSelect, PwdAuth(pwd), ct: ct);
            return pack.Length == 2 ? await Hf14aRawAsync(opt, command, ct: ct) : [];
        }
        catch (Exception ex) when (IsRfFailure(ex)) { return []; }
    }

    /// <summary>READ of four pages from <paramref name="page"/>, retrying transient RF failures; null if refused.</summary>
    /// <remarks>With <paramref name="live"/> the first attempt reuses the selected card.</remarks>
    private async Task<byte[]?> UltralightReadAsync(int page, bool live, byte[]? pwd, CancellationToken ct)
    {
        for (var i = 0; i < RfAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var r = await UltralightCommandAsync([0x30, (byte)page], ct, reselect: !(live && i == 0), pwd);
            if (r.Length == 16) return r;
        }
        return null;
    }

    /// <summary>Switches the reader field off (an empty raw frame without keep-field).</summary>
    private async Task FieldOffAsync(CancellationToken ct)
    {
        try { await Hf14aRawAsync(RawOpt.None, [], ct: ct); }
        catch (Exception ex) when (IsRfFailure(ex)) { /* best effort */ }
    }

    // ---- Raw ISO14443-A exchange (Hf14aRaw) ---------------------------

    /// <summary>Option bits for <see cref="Command.Hf14aRaw"/> (big-endian bitfield, MSB first).</summary>
    [Flags]
    private enum RawOpt : byte
    {
        None = 0,
        CheckResponseCrc = 1 << 2,
        KeepRfField = 1 << 3,
        AutoSelect = 1 << 4,
        AppendCrc = 1 << 5,
        WaitResponse = 1 << 6,
        ActivateRfField = 1 << 7,
    }

    /// <summary>
    /// Sends a raw ISO14443-A frame and returns the tag's reply. Mirrors the
    /// reference client's <c>hf14a_raw</c>: a 1-byte option field, a 16-bit
    /// response timeout and a 16-bit bit length precede the data.
    /// </summary>
    private async Task<byte[]> Hf14aRawAsync(
        RawOpt opt, byte[] data, int? bitLen = null, int timeoutMs = 200, CancellationToken ct = default)
    {
        var buf = BuildRaw14aPayload(opt, data, bitLen, timeoutMs);
        var f = await conn.SendAsync(Command.Hf14aRaw, buf, timeoutMs: timeoutMs + 1500, ct: ct);
        return f.Data;
    }

    /// <summary>
    /// Sends a raw ISO14443-A frame and requires <see cref="Status.HfTagOk"/>, returning the tag's reply.
    /// </summary>
    public async Task<byte[]> Send14aRawAsync(
        byte[] data, int timeoutMs = 1000, int? bitLen = null,
        bool activateRfField = true, bool waitResponse = true, bool appendCrc = true,
        bool autoSelect = true, bool keepRfField = false, bool checkResponseCrc = true,
        CancellationToken ct = default)
    {
        var opt = RawOpt.None;
        if (activateRfField) opt |= RawOpt.ActivateRfField;
        if (waitResponse) opt |= RawOpt.WaitResponse;
        if (appendCrc) opt |= RawOpt.AppendCrc;
        if (autoSelect) opt |= RawOpt.AutoSelect;
        if (keepRfField) opt |= RawOpt.KeepRfField;
        if (checkResponseCrc) opt |= RawOpt.CheckResponseCrc;

        var buf = BuildRaw14aPayload(opt, data, bitLen, timeoutMs);
        var f = await conn.SendExpectAsync(Command.Hf14aRaw, Status.HfTagOk, buf, timeoutMs: timeoutMs + 1500, ct: ct);
        return f.Data;
    }

    private static byte[] BuildRaw14aPayload(RawOpt opt, byte[] data, int? bitLen, int timeoutMs)
    {
        var bits = bitLen ?? data.Length * 8;
        var buf = new byte[5 + data.Length];
        buf[0] = (byte)opt;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(1, 2), (ushort)timeoutMs);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(3, 2), (ushort)bits);
        data.CopyTo(buf, 5);
        return buf;
    }

    // ---- Magic-card detection -----------------------------------------

    /// <summary>
    /// Probes the card on the reader and reports which magic generation it is,
    /// or <c>null</c> if no tag answers. Gen1a is identified by its magic
    /// wakeup and Gen3 by its backdoor command; anything else that selects
    /// normally is reported as Gen2 (the generic / CUID case).
    /// </summary>
    public async Task<MagicGeneration?> DetectMagicAsync(CancellationToken ct = default)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);

        // Gen1a: the magic wakeup (0x40 at 7 bits, then 0x43) answers with an ACK (0x0a).
        try
        {
            var r = await Hf14aRawAsync(RawOpt.ActivateRfField | RawOpt.WaitResponse | RawOpt.KeepRfField,
                [0x40], bitLen: 7, ct: ct);
            if (r.Length > 0 && (r[0] & 0x0f) == 0x0a)
            {
                await DropFieldAsync(ct);
                return MagicGeneration.Gen1a;
            }
        }
        catch { /* not a Gen1a card */ }
        await DropFieldAsync(ct);

        // Any ordinary 14443-A tag must select for the remaining checks.
        var tags = await Hf14aScanAsync(ct);
        if (tags.Count == 0) return null;

        // Gen3: reading block 0 (0x30 0x00) without authentication answers with 16 data bytes + 2 CRC.
        try
        {
            var r = await Hf14aRawAsync(
                RawOpt.ActivateRfField | RawOpt.WaitResponse | RawOpt.AppendCrc | RawOpt.AutoSelect,
                [0x30, 0x00], ct: ct);
            if (r.Length == 18)
                return MagicGeneration.Gen3;
        }
        catch { /* not a Gen3 card */ }

        return MagicGeneration.Gen2;
    }

    /// <summary>Drops the RF field so a probe does not leave a card half-selected.</summary>
    private async Task DropFieldAsync(CancellationToken ct)
    {
        try
        {
            // HALT (0x50 0x00) with the field released.
            await Hf14aRawAsync(RawOpt.AppendCrc, [0x50, 0x00], ct: ct);
        }
        catch { /* best effort */ }
    }

    // ---- Write a dump to a magic card (Gen1a / Gen2 / Gen3) -----------

    /// <summary>
    /// Writes a MIFARE Classic dump onto a magic card physically on the reader.
    /// <list type="bullet">
    /// <item>Gen1a: magic wakeup, then every block (block 0 included) is written raw with no keys.</item>
    /// <item>Gen2 / CUID: finds the target's sector keys using the source dump's keys, then the dictionary; block 0 is skipped unless explicitly enabled.</item>
    /// <item>Gen3: data blocks are written like Gen2, and block 0 is set with the backdoor command.</item>
    /// </list>
    /// Returns the blocks that could not be written. Per-block states go to <paramref name="blocks"/>
    /// (first a Pending tick covering the whole card, so a listener can size itself).
    /// </summary>
    public Task<IReadOnlyList<int>> WriteMifareDumpToCardAsync(
        MifareDump dump, IReadOnlyList<byte[]> keyDict, MagicGeneration gen = MagicGeneration.Gen2,
        IProgress<MifareProgress>? progress = null, CancellationToken ct = default,
        IProgress<MifareBlockProgress>? blocks = null, IProgress<MifareKeyProgress>? keyProgress = null,
        MifareDump? targetKeys = null, bool writeGen2Block0 = false, MifareWriteSession? session = null,
        Func<MifareBlock0ValidationResult, CancellationToken, Task<bool>>? confirmBlock0 = null)
    {
        session ??= new MifareWriteSession(dump, gen, writeGen2Block0, targetKeys);
        session.ValidatePlan(dump, gen, writeGen2Block0);
        return gen switch
        {
            MagicGeneration.Gen1a => WriteGen1aAsync(session, progress, blocks, confirmBlock0, ct),
            MagicGeneration.Gen3 => WriteGen2Or3Async(session, keyDict, backdoorBlock0: true, progress, blocks, keyProgress, confirmBlock0, ct),
            _ => WriteGen2Or3Async(session, keyDict, backdoorBlock0: false, progress, blocks, keyProgress, confirmBlock0, ct),
        };
    }

    private async Task StartMifareWriteAsync(MifareWriteSession session,
        IProgress<MifareProgress>? progress, IProgress<MifareBlockProgress>? blocks,
        Func<MifareBlock0ValidationResult, CancellationToken, Task<bool>>? confirmBlock0, CancellationToken ct)
    {
        await SetDeviceModeAsync(DeviceMode.Reader, ct);
        var tags = await Hf14aScanAsync(ct);
        if (tags.Count != 1) throw new InvalidOperationException(Strings.Recovery_PlaceExactlyOne);
        session.ValidateTarget(tags[0].Uid, tags[0].Atqa, tags[0].Sak);
        if (session.NeedsWrite(0) && session.Source.GetBlock(0) is { Length: 16 } block0)
        {
            var validation = MifareBlock0Validation.Validate(block0, session.Source.Uid, tags[0].Uid, tags[0].Atqa, tags[0].Sak);
            if (validation.HasIssues)
            {
                if (confirmBlock0 is not null)
                {
                    if (!await confirmBlock0(validation, ct))
                        throw new OperationCanceledException(Strings.Write_Block0Cancelled, ct);
                }
                else if (validation.Issues.Any(i => i.Kind == MifareBlock0IssueKind.UidLengthMismatch))
                {
                    throw new InvalidOperationException(validation.FormatSummary());
                }
            }
        }
        if (!session.Started) blocks?.Report(new MifareBlockProgress(0, session.Source.BlockCount, MifareBlockState.Pending));
        session.Started = true;
        foreach (var block in session.WrittenBlocks)
            blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.Read));
        progress?.Report(new MifareProgress(session.WrittenBlocks.Count, session.Total, session.WrittenBlocks.Count));
    }

    /// <summary>Gen2 / Gen3 shared path: auth + write each block, with Gen3's backdoor used for block 0.</summary>
    private async Task<IReadOnlyList<int>> WriteGen2Or3Async(
        MifareWriteSession session, IReadOnlyList<byte[]> keyDict, bool backdoorBlock0,
        IProgress<MifareProgress>? progress, IProgress<MifareBlockProgress>? blocks,
        IProgress<MifareKeyProgress>? keyProgress,
        Func<MifareBlock0ValidationResult, CancellationToken, Task<bool>>? confirmBlock0, CancellationToken ct)
    {
        await StartMifareWriteAsync(session, progress, blocks, confirmBlock0, ct);
        var dump = session.Source;
        var failed = new List<int>();

        for (var s = 0; s < dump.SectorCount; s++)
        {
            ct.ThrowIfCancellationRequested();
            var first = MifareClassic.SectorFirstBlock(s);
            var count = MifareClassic.BlocksInSector(s);

            // Authenticate against the target before writing; the source dump's keys may differ.
            // Use the same search and progress reporting as reading, without changing the source dump.
            if (!Enumerable.Range(first, count).Any(session.NeedsWrite)) continue;
            var targetKeys = session.TargetKeys;
            // A cancelled trailer write may have committed before its acknowledgement was lost.
            // Include the planned trailer keys as fallbacks, even for an imported unauthenticated dump.
            var trailer = dump.GetBlock(MifareClassic.SectorTrailerBlock(s));
            var sourceA = new[] { targetKeys?.KeyA[s], dump.KeyA[s], trailer is { Length: 16 } && !dump.KeyAUnknown[s] ? trailer[..6] : null }
                .OfType<byte[]>().ToArray();
            var sourceB = new[] { targetKeys?.KeyB[s], dump.KeyB[s], trailer is { Length: 16 } && !dump.KeyBUnknown[s] ? trailer[10..] : null }
                .OfType<byte[]>().ToArray();
            var needsKeys = Enumerable.Range(first, count)
                .Any(b => (b != 0 || !backdoorBlock0) && session.NeedsWrite(b));
            var keyA = needsKeys
                ? await FindSectorKeyAsync(first, MfKeyType.A, s, keyDict, sourceA, sourceB, keyProgress, ct) : null;
            var keyB = needsKeys
                ? await FindSectorKeyAsync(first, MfKeyType.B, s, keyDict, sourceB, sourceA, keyProgress, ct) : null;
            session.StoreKeys(s, keyA, keyB);
            var candidates = new List<(MfKeyType type, byte[] key)>();
            if (keyA is not null) candidates.Add((MfKeyType.A, keyA));
            if (keyB is not null) candidates.Add((MfKeyType.B, keyB));

            for (var b = 0; b < count; b++)
            {
                var block = first + b;
                if (!session.NeedsWrite(block)) continue;
                ct.ThrowIfCancellationRequested();
                var data = dump.GetBlock(block);
                if (data is null || data.Length != 16) continue;
                blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.Reading));

                bool ok;
                if (block == 0 && backdoorBlock0)
                {
                    ok = await WriteGen3Block0Async(data, session.TargetKeys!.Uid, CancellationToken.None);
                }
                else
                {
                    ok = false;
                    foreach (var (kt, key) in candidates)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            // Finish the current write transaction even after Stop, so its acknowledgement
                            // (and any changed UID/keys) is retained before cancellation stops the next block.
                            if (await Mf1WriteBlockAsync(block, kt, key, data, CancellationToken.None)) { ok = true; break; }
                        }
                        catch (Exception ex) when (IsRfFailure(ex)) { /* try the next key */ }
                    }
                }

                if (ok) session.Confirm(block); else failed.Add(block);
                blocks?.Report(new MifareBlockProgress(block, 1, ok ? MifareBlockState.Read : MifareBlockState.ReadError));
                progress?.Report(new MifareProgress(session.WrittenBlocks.Count + failed.Count, session.Total, session.WrittenBlocks.Count));
            }
        }

        return failed;
    }

    /// <summary>
    /// Sets block 0 of a Gen3 card with the backdoor command (0x90 0xFB 0xCC 0xCC …): first the
    /// whole block, then a UID-only fallback. The card does not answer, so success is confirmed by
    /// rescanning and comparing the UID, as the reference client does.
    /// </summary>
    private async Task<bool> WriteGen3Block0Async(byte[] block0, byte[] currentUid, CancellationToken ct)
    {
        const RawOpt opt = RawOpt.ActivateRfField | RawOpt.WaitResponse | RawOpt.AppendCrc | RawOpt.AutoSelect;
        // UID length is taken from the current tag (4, 7 or 10 bytes); block 0 starts with the UID.
        var uidLen = currentUid.Length is 4 or 7 or 10 ? currentUid.Length : 4;
        var newUid = block0[..Math.Min(uidLen, block0.Length)];

        try
        {
            // Whole block 0.
            var whole = new byte[5 + 16];
            whole[0] = 0x90; whole[1] = 0xFB; whole[2] = 0xCC; whole[3] = 0xCC; whole[4] = 0x10;
            block0.CopyTo(whole, 5);
            await Hf14aRawAsync(opt, whole, timeoutMs: 1000, ct: ct);

            // UID only.
            var uidCmd = new byte[5 + newUid.Length];
            uidCmd[0] = 0x90; uidCmd[1] = 0xFB; uidCmd[2] = 0xCC; uidCmd[3] = 0xCC; uidCmd[4] = (byte)newUid.Length;
            newUid.CopyTo(uidCmd, 5);
            await Hf14aRawAsync(opt, uidCmd, timeoutMs: 1000, ct: ct);
        }
        catch (Exception ex) when (IsRfFailure(ex)) { /* the card reboots without answering */ }

        // The card reboots after the backdoor write; give it a moment, then confirm by UID.
        await Task.Delay(500, ct);
        try
        {
            var tags = await Hf14aScanAsync(ct);
            return tags.Count > 0 && tags[0].Uid.AsSpan().SequenceEqual(newUid);
        }
        catch (Exception ex) when (IsRfFailure(ex)) { return false; }
    }

    /// <summary>Gen1a path: write every block raw with no authentication (block 0 included).</summary>
    private async Task<IReadOnlyList<int>> WriteGen1aAsync(
        MifareWriteSession session, IProgress<MifareProgress>? progress, IProgress<MifareBlockProgress>? blocks,
        Func<MifareBlock0ValidationResult, CancellationToken, Task<bool>>? confirmBlock0, CancellationToken ct)
    {
        await StartMifareWriteAsync(session, progress, blocks, confirmBlock0, ct);
        var dump = session.Source;
        var failed = new List<int>();

        try
        {
            for (var block = 0; block < dump.BlockCount; block++)
            {
                ct.ThrowIfCancellationRequested();
                if (!session.NeedsWrite(block)) continue;
                var data = dump.GetBlock(block);
                if (data is null || data.Length != 16) continue;

                blocks?.Report(new MifareBlockProgress(block, 1, MifareBlockState.Reading));
                var ok = await Gen1aWriteBlockAsync(block, data, CancellationToken.None);
                if (ok) session.Confirm(block); else failed.Add(block);
                blocks?.Report(new MifareBlockProgress(block, 1, ok ? MifareBlockState.Read : MifareBlockState.ReadError));
                progress?.Report(new MifareProgress(session.WrittenBlocks.Count + failed.Count, session.Total, session.WrittenBlocks.Count));
            }
        }
        finally
        {
            // Also after a cancel: the field must not stay on.
            if (!conn.IsClosed) await DropFieldAsync(CancellationToken.None);
        }

        return failed;
    }

    /// <summary>
    /// Writes one block on a Gen1a card. Each attempt resets the field, replays the
    /// magic wakeup (0x40 at 7 bits, then 0x43), then sends 0xA0 + block and the 16
    /// data bytes: the same per-block unlock the reference client uses, retried a few times.
    /// </summary>
    private async Task<bool> Gen1aWriteBlockAsync(int block, byte[] data, CancellationToken ct)
    {
        const RawOpt baseOpt = RawOpt.ActivateRfField | RawOpt.WaitResponse;
        for (var retry = 0; retry < 5; retry++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // Reset / wake the card (default options: field on, auto-select, CRC).
                await Hf14aRawAsync(baseOpt | RawOpt.AppendCrc | RawOpt.AutoSelect | RawOpt.CheckResponseCrc,
                    [0x00], ct: ct);
                // Magic wakeup, keeping the field between frames; no CRC, no auto-select.
                await Hf14aRawAsync(baseOpt | RawOpt.KeepRfField, [0x40], bitLen: 7, ct: ct);
                await Hf14aRawAsync(baseOpt | RawOpt.KeepRfField, [0x43], ct: ct);
                // Write command and payload (CRC appended, field kept).
                await Hf14aRawAsync(baseOpt | RawOpt.AppendCrc | RawOpt.KeepRfField,
                    [0xA0, (byte)block], ct: ct);
                var output = await Hf14aRawAsync(baseOpt | RawOpt.AppendCrc | RawOpt.KeepRfField, data, ct: ct);
                if (output.Length > 0 && (output[0] & 0x0f) == 0x0a) return true;
                await Task.Delay(100, ct);
            }
            catch (Exception ex) when (IsRfFailure(ex)) { /* retry */ }
        }
        return false;
    }

    // ---- Settings ------------------------------------------------------

    public async Task<AnimationMode> GetAnimationModeAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetAnimationMode, Status.Success, ct: ct);
        return (AnimationMode)(f.Data.Length > 0 ? f.Data[0] : 0);
    }

    public Task SetAnimationModeAsync(AnimationMode mode, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetAnimationMode, Status.Success, [(byte)mode], ct: ct);

    public async Task<int> GetSleepTimeoutAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetSleepTimeout, Status.Success, ct: ct);
        return f.Data.Length > 0 ? f.Data[0] : 0;
    }

    public Task SetSleepTimeoutAsync(int seconds, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetSleepTimeout, Status.Success, [(byte)seconds], ct: ct);

    public async Task<ButtonPressFunction> GetButtonConfigAsync(ButtonType button, bool longPress, CancellationToken ct = default)
    {
        var cmd = longPress ? Command.GetLongButtonPressConfig : Command.GetButtonPressConfig;
        var f = await conn.SendExpectAsync(cmd, Status.Success, [(byte)button], ct: ct);
        return (ButtonPressFunction)(f.Data.Length > 0 ? f.Data[0] : 0);
    }

    public Task SetButtonConfigAsync(ButtonType button, bool longPress, ButtonPressFunction fn, CancellationToken ct = default)
    {
        var cmd = longPress ? Command.SetLongButtonPressConfig : Command.SetButtonPressConfig;
        return conn.SendExpectAsync(cmd, Status.Success, [(byte)button, (byte)fn], ct: ct);
    }

    public Task SaveSettingsAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SaveSettings, Status.Success, ct: ct);

    public Task ResetSettingsAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.ResetSettings, Status.Success, ct: ct);

    public async Task<int> GetLongPressThresholdAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetLongPressThreshold, Status.Success, ct: ct);
        return f.Data.Length >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(f.Data) : 0;
    }

    public Task SetLongPressThresholdAsync(int ms, CancellationToken ct = default)
    {
        var data = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(data, (ushort)ms);
        return conn.SendExpectAsync(Command.SetLongPressThreshold, Status.Success, data, ct: ct);
    }

    public async Task<bool> GetButtonWakeLockAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetButtonWakeLock, Status.Success, ct: ct);
        return f.Data.Length > 0 && f.Data[0] != 0;
    }

    public Task SetButtonWakeLockAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetButtonWakeLock, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public async Task<int> GetLedBrightnessAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetLedBrightness, Status.Success, ct: ct);
        return f.Data.Length > 0 ? Math.Clamp((int)f.Data[0], 0, 100) : 100;
    }

    public Task SetLedBrightnessAsync(int percent, CancellationToken ct = default)
    {
        if (percent is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(percent), "LED brightness must be between 0 and 100.");
        return conn.SendExpectAsync(Command.SetLedBrightness, Status.Success, [(byte)percent], ct: ct);
    }

    // ---- BLE -----------------------------------------------------------

    public async Task<bool> GetBlePairingEnableAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetBlePairingEnable, Status.Success, ct: ct);
        return f.Data.Length > 0 && f.Data[0] != 0;
    }

    public Task SetBlePairingEnableAsync(bool enabled, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.SetBlePairingEnable, Status.Success, [(byte)(enabled ? 1 : 0)], ct: ct);

    public async Task<string> GetBlePairingKeyAsync(CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.GetBlePairingKey, Status.Success, ct: ct);
        return Encoding.ASCII.GetString(f.Data);
    }

    public Task SetBlePairingKeyAsync(string pin, CancellationToken ct = default)
    {
        var bytes = Encoding.ASCII.GetBytes(pin);
        if (bytes.Length != 6) throw new ArgumentException(Strings.Chameleon_PinLength);
        return conn.SendExpectAsync(Command.SetBlePairingKey, Status.Success, bytes, ct: ct);
    }

    public Task DeleteAllBleBondsAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.DeleteAllBleBonds, Status.Success, ct: ct);

    /// <summary>Factory reset. The device closes the connection afterwards.</summary>
    public Task WipeFdsAsync(CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.WipeFds, Status.Success, timeoutMs: 5000, ct: ct);

    public Task EnterBootloaderAsync(CancellationToken ct = default) =>
        conn.SendAsync(Command.EnterBootloader, timeoutMs: 500, ct: ct);
}
