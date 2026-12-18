using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;

namespace ChameLab.Protocol;

public sealed partial class ChameleonClient
{
    private async Task<bool> HasCommandAsync(Command cmd, CancellationToken ct) =>
        (await GetCapabilitiesAsync(ct)).Contains((ushort)cmd);

    /// <summary>True when the connected firmware supports reading/writing slots without switching the active slot.</summary>
    public async Task<bool> SupportsSlotScopedCommandsAsync(CancellationToken ct = default) =>
        await HasCommandAsync(Command.Hf14aGetSlotAntiColl, ct)
        && await HasCommandAsync(Command.LfSetSlotEmuId, ct);

    internal static void DecodeHf14aAntiColl(byte[] d, CardSave card)
    {
        if (d.Length == 0) return;
        var o = 0;
        int uidLen = d[o++];
        if (d.Length < 1 + uidLen + 2 + 1) return;
        card.Uid = d[o..(o + uidLen)]; o += uidLen;
        card.Atqa = d[o..(o + 2)]; o += 2;
        card.Sak = d[o++];
        if (o < d.Length)
        {
            int atsLen = d[o++];
            card.Ats = d[o..Math.Min(d.Length, o + atsLen)];
        }
    }

    public static Hf14aTag DecodeHf14aIdentity(byte[] data)
    {
        var card = new CardSave();
        DecodeHf14aAntiColl(data, card);
        return new Hf14aTag(card.Uid, card.Atqa, card.Sak, card.Ats);
    }

    internal static byte[] EncodeHf14aAntiColl(byte[] uid, byte[] atqa, byte sak, byte[] ats)
    {
        if (uid.Length is not (4 or 7 or 10)) throw new ArgumentException(Strings.Device_UidLength);
        if (atqa.Length != 2) throw new ArgumentException(Strings.Device_AtqaLength);
        var data = new byte[1 + uid.Length + 2 + 1 + 1 + ats.Length];
        var o = 0;
        data[o++] = (byte)uid.Length;
        uid.CopyTo(data, o); o += uid.Length;
        atqa.CopyTo(data, o); o += 2;
        data[o++] = sak;
        data[o++] = (byte)ats.Length;
        ats.CopyTo(data, o);
        return data;
    }

    /// <summary>Fixed-size entry used by firmware commands 4914/4915 for one HF identity.</summary>
    public const int HfCycleEntrySize = 269;

    private static byte[] EncodeHfCycleEntry(byte[] uid, byte[] atqa, byte sak, byte[] ats)
    {
        if (uid.Length is not (4 or 7 or 10)) throw new ArgumentException(Strings.Device_UidLength);
        if (atqa.Length != 2) throw new ArgumentException(Strings.Device_AtqaLength);
        if (ats.Length > 254) throw new ArgumentException("ATS is too long.", nameof(ats));
        var entry = new byte[HfCycleEntrySize];
        entry[0] = (byte)uid.Length;
        uid.CopyTo(entry, 1);
        atqa.CopyTo(entry, 11);
        entry[13] = sak;
        entry[14] = (byte)ats.Length;
        ats.CopyTo(entry, 15);
        return entry;
    }

    private static byte[] DecodeHfCycleEntry(ReadOnlySpan<byte> entry)
    {
        int uidLen = entry[0];
        int atsLen = entry[14];
        var data = new byte[1 + uidLen + 2 + 1 + 1 + atsLen];
        data[0] = entry[0];
        entry.Slice(1, uidLen).CopyTo(data.AsSpan(1));
        entry.Slice(11, 2).CopyTo(data.AsSpan(1 + uidLen));
        data[3 + uidLen] = entry[13];
        data[4 + uidLen] = entry[14];
        entry.Slice(15, atsLen).CopyTo(data.AsSpan(5 + uidLen));
        return data;
    }

    /// <summary>Identities to present on each HF field appearance, in order, in this slot.</summary>
    public async Task SetHfCycleAsync(int slot1Based, IReadOnlyList<(byte[] Uid, byte[] Atqa, byte Sak, byte[] Ats)> identities,
        CancellationToken ct = default)
    {
        if (slot1Based is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(slot1Based));
        if (identities.Count is < 1 or > 8) throw new ArgumentException("A HF cycle holds 1 to 8 cards.", nameof(identities));
        var payload = new byte[2 + identities.Count * HfCycleEntrySize];
        payload[0] = (byte)(slot1Based - 1);
        payload[1] = (byte)identities.Count;
        for (var i = 0; i < identities.Count; i++)
        {
            var (uid, atqa, sak, ats) = identities[i];
            EncodeHfCycleEntry(uid, atqa, sak, ats).CopyTo(payload, 2 + i * HfCycleEntrySize);
        }
        await conn.SendExpectAsync(Command.HfSetSlotCycle, Status.Success, payload, ct: ct);
    }

    public Task ClearHfCycleAsync(int slot1Based, CancellationToken ct = default) =>
        conn.SendExpectAsync(Command.HfSetSlotCycle, Status.Success, [(byte)(slot1Based - 1), 0], ct: ct);

    public async Task<IReadOnlyList<byte[]>> GetHfCycleAsync(int slot1Based, CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.HfGetSlotCycle, Status.Success, [(byte)(slot1Based - 1)], ct: ct);
        if (f.Data.Length == 0 || f.Data[0] == 0) return [];
        var count = Math.Min((int)f.Data[0], 8);
        var result = new List<byte[]>(count);
        for (var i = 0; i < count; i++)
        {
            var offset = 1 + i * HfCycleEntrySize;
            if (f.Data.Length < offset + HfCycleEntrySize) break;
            result.Add(DecodeHfCycleEntry(f.Data.AsSpan(offset, HfCycleEntrySize)));
        }
        return result;
    }

    public async Task<(int Index, int Count, bool Emulating)> GetHfCyclePositionAsync(int slot1Based, CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.HfGetSlotCyclePos, Status.Success, [(byte)(slot1Based - 1)], ct: ct);
        return f.Data.Length < 3 ? (0, 0, false) : (f.Data[0], f.Data[1], f.Data[2] != 0);
    }

    public async Task<Hf14aTag> GetHf14aEmulatorIdentityAsync(int slot1Based, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.Hf14aGetSlotAntiColl, ct))
        {
            var card = new CardSave();
            var f = await conn.SendExpectAsync(Command.Hf14aGetSlotAntiColl, Status.Success, [(byte)(slot1Based - 1)], ct: ct);
            DecodeHf14aAntiColl(f.Data, card);
            return new Hf14aTag(card.Uid, card.Atqa, card.Sak, card.Ats);
        }
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { return await GetHf14aEmulatorIdentityAsync(ct); }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task Hf14aSetAntiCollDataAsync(int slot1Based, byte[] uid, byte[] atqa, byte sak, byte[] ats, CancellationToken ct = default)
    {
        var encoded = EncodeHf14aAntiColl(uid, atqa, sak, ats);
        if (await HasCommandAsync(Command.Hf14aSetSlotAntiColl, ct))
        {
            var payload = new byte[1 + encoded.Length];
            payload[0] = (byte)(slot1Based - 1);
            encoded.CopyTo(payload, 1);
            await conn.SendExpectAsync(Command.Hf14aSetSlotAntiColl, Status.Success, payload, ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await conn.SendExpectAsync(Command.Hf14aSetAntiCollData, Status.Success, encoded, ct: ct);
    }

    public Task Mf1WriteSlotEmuBlockDataAsync(int slot1Based, int startBlock, byte[] blockData, CancellationToken ct = default)
    {
        if (blockData.Length == 0 || blockData.Length % 16 != 0)
            throw new ArgumentException(Strings.Device_EmulatorBlocks);
        var data = new byte[2 + blockData.Length];
        data[0] = (byte)(slot1Based - 1);
        data[1] = (byte)startBlock;
        blockData.CopyTo(data, 2);
        return conn.SendExpectAsync(Command.Mf1WriteSlotEmuBlockData, Status.Success, data, timeoutMs: 5000, ct: ct);
    }

    public async Task<byte[]> Mf1ReadSlotEmuBlockDataAsync(int slot1Based, int startBlock, int count, CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf1ReadSlotEmuBlockData, Status.Success,
            [(byte)(slot1Based - 1), (byte)startBlock, (byte)count], timeoutMs: 5000, ct: ct);
        return f.Data;
    }

    public Task Mf0WriteSlotEmuPagesAsync(int slot1Based, int startPage, byte[] pages, CancellationToken ct = default)
    {
        if (pages.Length == 0 || pages.Length % 4 != 0)
            throw new ArgumentException(Strings.Device_PageData);
        var data = new byte[3 + pages.Length];
        data[0] = (byte)(slot1Based - 1);
        data[1] = (byte)startPage;
        data[2] = (byte)(pages.Length / 4);
        pages.CopyTo(data, 3);
        return conn.SendExpectAsync(Command.Mf0NtagWriteSlotEmuPageData, Status.Success, data, timeoutMs: 5000, ct: ct);
    }

    public async Task<byte[]> Mf0ReadSlotEmuPagesAsync(int slot1Based, int startPage, int count, CancellationToken ct = default)
    {
        var f = await conn.SendExpectAsync(Command.Mf0NtagReadSlotEmuPageData, Status.Success,
            [(byte)(slot1Based - 1), (byte)startPage, (byte)count], timeoutMs: 5000, ct: ct);
        return f.Data;
    }

    public async Task<Mf1EmulatorSettings> GetMf1SlotEmulatorConfigAsync(int slot1Based, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.Mf1GetSlotEmulatorConfig, ct))
        {
            var d = (await conn.SendExpectAsync(Command.Mf1GetSlotEmulatorConfig, Status.Success,
                [(byte)(slot1Based - 1)], ct: ct)).Data;
            if (d.Length < 11) throw new System.IO.InvalidDataException(Strings.Device_IncompleteResponse);
            var prng = Enum.IsDefined((MifareClassicPrngType)d[6]) ? (MifareClassicPrngType?)d[6] : null;
            var staticNonce = (uint?)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(7, 4));
            return new Mf1EmulatorSettings(
                Gen1a: d[1] != 0,
                Gen2: d[2] != 0,
                BlockAntiColl: d[3] != 0,
                Detection: d[0] != 0,
                WriteMode: (EmulatorWriteMode)d[4],
                Prng: prng,
                FieldOffReset: d[5] != 0,
                StaticNonce: staticNonce);
        }
        var settings = await ReadEmulatorSettingsAsync(new SlotInfo { Index = slot1Based, HfType = TagSpecificType.Mifare1024 }, ct);
        return settings.Mf1!;
    }

    public Task SetMf1SlotEmulatorConfigAsync(
        int slot1Based,
        byte mask,
        bool detection = false,
        bool gen1a = false,
        bool gen2 = false,
        bool blockAntiColl = false,
        EmulatorWriteMode writeMode = EmulatorWriteMode.Normal,
        bool fieldOffReset = false,
        MifareClassicPrngType prng = MifareClassicPrngType.Weak,
        uint staticNonce = Mf1PrngConfig.DefaultStaticNonce,
        CancellationToken ct = default)
    {
        var data = new byte[13];
        data[0] = (byte)(slot1Based - 1);
        data[1] = mask;
        data[2] = (byte)(detection ? 1 : 0);
        data[3] = (byte)(gen1a ? 1 : 0);
        data[4] = (byte)(gen2 ? 1 : 0);
        data[5] = (byte)(blockAntiColl ? 1 : 0);
        data[6] = (byte)writeMode;
        data[7] = (byte)(fieldOffReset ? 1 : 0);
        data[8] = (byte)prng;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(9, 4), staticNonce);
        return conn.SendExpectAsync(Command.Mf1SetSlotEmulatorConfig, Status.Success, data, ct: ct);
    }

    public sealed record Mf0SlotInfo(
        Mf0EmulatorSettings Settings,
        int NrPages,
        byte[] Version,
        byte[] Signature,
        int[] Counters,
        byte CounterMask);

    public async Task<Mf0SlotInfo> GetMf0SlotInfoAsync(int slot1Based, CancellationToken ct = default)
    {
        var d = (await conn.SendExpectAsync(Command.Mf0NtagGetSlotEmulatorConfig, Status.Success,
            [(byte)(slot1Based - 1)], ct: ct)).Data;
        if (d.Length < 59) throw new System.IO.InvalidDataException(Strings.Device_IncompleteResponse);
        var settings = new Mf0EmulatorSettings(
            UidMagic: d[1] != 0,
            WriteMode: (EmulatorWriteMode)d[2],
            Detection: d[0] != 0);
        int nrPages = d[3];
        var version = d[4] != 0 ? d[5..13] : [];
        var signature = d[13] != 0 ? d[14..46] : [];
        var ctrMask = d[46];
        var counters = new List<int>(3);
        for (var i = 0; i < 3; i++)
        {
            if ((ctrMask & (1 << i)) == 0) continue;
            var o = 47 + i * 4;
            counters.Add(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16));
        }
        return new Mf0SlotInfo(settings, nrPages, version, signature, [.. counters], ctrMask);
    }

    public Task SetMf0SlotConfigAsync(
        int slot1Based,
        byte mask,
        bool detection = false,
        bool uidMagic = false,
        EmulatorWriteMode writeMode = EmulatorWriteMode.Normal,
        byte[]? version = null,
        byte[]? signature = null,
        IReadOnlyList<int>? counters = null,
        bool resetTearing = true,
        bool resetAuthCount = false,
        CancellationToken ct = default)
    {
        var data = new byte[59];
        data[0] = (byte)(slot1Based - 1);
        data[1] = mask;
        data[2] = (byte)(detection ? 1 : 0);
        data[3] = (byte)(uidMagic ? 1 : 0);
        data[4] = (byte)writeMode;
        if (version is { Length: 8 }) version.CopyTo(data, 5);
        if (signature is { Length: 32 }) signature.CopyTo(data, 13);
        if (counters is { Count: > 0 })
        {
            byte ctrMask = 0;
            for (var i = 0; i < Math.Min(3, counters.Count); i++)
            {
                ctrMask |= (byte)(1 << i);
                var o = 46 + i * 4;
                data[o] = (byte)(resetTearing ? 0x80 : 0x00);
                var v = counters[i];
                data[o + 1] = (byte)(v & 0xFF);
                data[o + 2] = (byte)((v >> 8) & 0xFF);
                data[o + 3] = (byte)((v >> 16) & 0xFF);
            }
            data[45] = ctrMask;
        }
        data[58] = (byte)(resetAuthCount ? 1 : 0);
        return conn.SendExpectAsync(Command.Mf0NtagSetSlotEmulatorConfig, Status.Success, data, ct: ct);
    }

    public async Task<byte[]> GetLfEmulatorIdAsync(int slot1Based, TagSpecificType type, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.LfGetSlotEmuId, ct))
        {
            var f = await conn.SendExpectAsync(Command.LfGetSlotEmuId, Status.Success, [(byte)(slot1Based - 1)], ct: ct);
            if (f.Data.Length < 3) throw new System.IO.InvalidDataException(Strings.Device_IncompleteResponse);
            if (type == TagSpecificType.Indala && BinaryPrimitives.ReadUInt16BigEndian(f.Data) != (ushort)type)
                throw new ChameleonException(Status.InvalidSlotType.Describe(), Status.InvalidSlotType);
            return f.Data[2..];
        }
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { return await GetLfEmulatorIdAsync(type, ct); }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task SetLfEmulatorIdAsync(int slot1Based, TagSpecificType type, byte[] id, CancellationToken ct = default)
    {
        var len = type.LfIdLength();
        if (len > 0 && id.Length != len)
            throw new ArgumentException(string.Format(Strings.Device_IdLengthGot, type.DisplayName(), len, id.Length));
        if (await HasCommandAsync(Command.LfSetSlotEmuId, ct))
        {
            var data = new byte[3 + id.Length];
            data[0] = (byte)(slot1Based - 1);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(1), (ushort)type);
            id.CopyTo(data, 3);
            await conn.SendExpectAsync(Command.LfSetSlotEmuId, Status.Success, data, ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await SetLfEmulatorIdAsync(type, id, ct);
    }

    public async Task SetLfCycleAsync(int slot1Based, LfCardCycle cycle, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.LfSetSlotCycle, ct))
        {
            var mode = cycle.EncodeMode();
            var freqs = LfCardCycle.EncodeFrequencies(cycle.AllFrequenciesHz);
            var encodedCycle = cycle.Encode();
            var cyclePayload = new byte[1 + encodedCycle.Length];
            cyclePayload[0] = (byte)(slot1Based - 1);
            encodedCycle.CopyTo(cyclePayload, 1);
            await conn.SendExpectAsync(Command.LfSetSlotCycle, Status.Success, cyclePayload, ct: ct);
            if (cycle.Extras.Length > 0 && await HasCommandAsync(Command.LfSetSlotCycleMode, ct))
            {
                await conn.SendExpectAsync(Command.LfSetSlotCycleMode, Status.Success,
                    [(byte)(slot1Based - 1), .. mode], ct: ct);
            }
            if (await HasCommandAsync(Command.LfSetSlotFreq, ct))
            {
                await conn.SendExpectAsync(Command.LfSetSlotFreq, Status.Success,
                    [(byte)(slot1Based - 1), .. freqs], ct: ct);
            }
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await SetLfCycleAsync(cycle, ct);
    }

    public async Task<int[]> GetLfFrequenciesAsync(int slot1Based, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.LfGetAllFrequencies, ct))
        {
            var all = await GetAllLfFrequenciesAsync(ct);
            return slot1Based is >= 1 and <= 8 && all[slot1Based - 1] is { } slotFreqs ? slotFreqs : [];
        }
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { return await GetLfFrequenciesAsync(ct); }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task SetLfFrequenciesAsync(int slot1Based, int[] freqsHz, CancellationToken ct = default)
    {
        var encoded = LfCardCycle.EncodeFrequencies(freqsHz);
        if (await HasCommandAsync(Command.LfSetSlotFreq, ct))
        {
            await conn.SendExpectAsync(Command.LfSetSlotFreq, Status.Success,
                [(byte)(slot1Based - 1), .. encoded], ct: ct);
            return;
        }
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { await conn.SendExpectAsync(Command.LfSetFrequency, Status.Success, encoded, ct: ct); }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task ApplyEmulatorSettingsAsync(int slot1Based, SlotEmulatorSettings settings, CancellationToken ct = default)
    {
        if (settings == SlotEmulatorSettings.None) return;
        if (settings.Mf1 is { } m && await HasCommandAsync(Command.Mf1SetSlotEmulatorConfig, ct))
        {
            byte mask = 0x1F;
            if (m.FieldOffReset is not null) mask |= 0x20;
            if (m.Prng is not null) mask |= 0x40;
            if (m.Prng == MifareClassicPrngType.Static && m.StaticNonce is not null) mask |= 0x80;
            await SetMf1SlotEmulatorConfigAsync(
                slot1Based,
                mask,
                detection: m.Detection,
                gen1a: m.Gen1a,
                gen2: m.Gen2,
                blockAntiColl: m.BlockAntiColl,
                writeMode: m.WriteMode,
                fieldOffReset: m.FieldOffReset ?? false,
                prng: m.Prng ?? MifareClassicPrngType.Weak,
                staticNonce: m.StaticNonce ?? Mf1PrngConfig.DefaultStaticNonce,
                ct: ct);
            return;
        }
        if (settings.Mf0 is { } u && await HasCommandAsync(Command.Mf0NtagSetSlotEmulatorConfig, ct))
        {
            byte mask = 0x06; // uidMagic (0x02) + writeMode (0x04)
            if (u.Detection is not null) mask |= 0x01;
            await SetMf0SlotConfigAsync(
                slot1Based,
                mask,
                detection: u.Detection ?? false,
                uidMagic: u.UidMagic,
                writeMode: u.WriteMode,
                ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await ApplyEmulatorSettingsAsync(settings, ct);
    }

    public async Task SetMf1PrngConfigAsync(int slot1Based, MifareClassicPrngType prng, uint? staticNonce, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(prng)) throw new ArgumentOutOfRangeException(nameof(prng));
        if (await HasCommandAsync(Command.Mf1SetSlotEmulatorConfig, ct))
        {
            byte mask = 0x40;
            if (staticNonce is not null) mask |= 0x80;
            await SetMf1SlotEmulatorConfigAsync(
                slot1Based,
                mask,
                prng: prng,
                staticNonce: staticNonce ?? Mf1PrngConfig.DefaultStaticNonce,
                ct: ct);
            return;
        }
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { await SetMf1PrngConfigAsync(prng, staticNonce, ct); }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task<byte[]> ReadSeosSlotDataAsync(int slot1Based, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.SeosReadSlotEmuData, ct))
            return (await conn.SendExpectAsync(Command.SeosReadSlotEmuData, Status.Success, [(byte)(slot1Based - 1)], ct: ct)).Data;
        var previous = await GetActiveSlotAsync(ct);
        if (previous != slot1Based) await SetActiveSlotAsync(slot1Based, ct);
        try { return (await conn.SendExpectAsync(Command.SeosReadEmuData, Status.Success, ct: ct)).Data; }
        finally
        {
            if (previous != slot1Based && previous is >= 1 and <= 8)
                await SetActiveSlotAsync(previous, CancellationToken.None);
        }
    }

    public async Task WriteSeosSlotDataAsync(int slot1Based, byte[] payload, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.SeosWriteSlotEmuData, ct))
        {
            await conn.SendExpectAsync(Command.SeosWriteSlotEmuData, Status.Success, [(byte)(slot1Based - 1), .. payload], ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await conn.SendExpectAsync(Command.SeosWriteEmuData, Status.Success, payload, ct: ct);
    }

    public async Task WriteSeosSlotKeysAsync(int slot1Based, byte[] keys48, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.SeosWriteSlotEmuKeys, ct))
        {
            await conn.SendExpectAsync(Command.SeosWriteSlotEmuKeys, Status.Success, [(byte)(slot1Based - 1), .. keys48], ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await conn.SendExpectAsync(Command.SeosWriteEmuKeys, Status.Success, keys48, ct: ct);
    }

    public async Task SetHf14a4SlotStaticResponseAsync(int slot1Based, byte[] payload, CancellationToken ct = default)
    {
        if (await HasCommandAsync(Command.Hf14a4SlotStaticResp, ct))
        {
            await conn.SendExpectAsync(Command.Hf14a4SlotStaticResp, Status.Success, [(byte)(slot1Based - 1), .. payload], ct: ct);
            return;
        }
        await SetActiveSlotAsync(slot1Based, ct);
        await conn.SendExpectAsync((Command)6003, Status.Success, payload, ct: ct);
    }
}
