using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;

namespace ChameLab.Protocol;

public sealed partial class ChameleonClient
{
    public Task<bool> SupportsManualHfProfilesAsync(CancellationToken ct = default) => HasCommandAsync(Command.HfSelectProfile, ct);
    public Task<bool> SupportsManualLfProfilesAsync(CancellationToken ct = default) => HasCommandAsync(Command.LfSelectProfile, ct);
    public Task<bool> SupportsProfileModeAsync(bool hf, CancellationToken ct = default) =>
        HasCommandAsync(hf ? Command.HfSetProfileMode : Command.LfSetProfileMode, ct);
    public Task<bool> SupportsProfileMetaAsync(bool hf, CancellationToken ct = default) =>
        HasCommandAsync(hf ? Command.HfSetProfileMeta : Command.LfSetProfileMeta, ct);
    public Task<bool> SupportsSlotColorModesAsync(CancellationToken ct = default) =>
        HasCommandAsync(Command.SetSlotColorMode, ct);

    public Task<CardProfilePosition?> GetHfProfilePositionAsync(int slot, CancellationToken ct = default) =>
        GetProfilePositionAsync(slot, Command.HfGetProfilePosition, ct);

    public Task<CardProfilePosition?> GetLfProfilePositionAsync(int slot, CancellationToken ct = default) =>
        GetProfilePositionAsync(slot, Command.LfGetProfilePosition, ct);

    public Task<(CardSwitchSettings Settings, uint Revision)?> GetHfProfileModeAsync(int slot, CancellationToken ct = default) =>
        GetProfileModeAsync(slot, true, ct);

    public Task<(CardSwitchSettings Settings, uint Revision)?> GetLfProfileModeAsync(int slot, CancellationToken ct = default) =>
        GetProfileModeAsync(slot, false, ct);

    public Task SetHfProfileModeAsync(int slot, uint revision, CardSwitchSettings settings, CancellationToken ct = default) =>
        SetProfileModeAsync(slot, true, revision, settings, ct);

    public Task SetLfProfileModeAsync(int slot, uint revision, CardSwitchSettings settings, CancellationToken ct = default) =>
        SetProfileModeAsync(slot, false, revision, settings, ct);

    private async Task<(CardSwitchSettings Settings, uint Revision)?> GetProfileModeAsync(int slot, bool hf, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        var cmd = hf ? Command.HfGetProfileMode : Command.LfGetProfileMode;
        if (!await HasCommandAsync(cmd, ct)) return null;
        var frame = await conn.SendExpectAsync(cmd, Status.Success, [(byte)(slot - 1)], ct: ct);
        if (frame.Data.Length != 7) throw new InvalidDataException("Invalid profile mode response.");
        var settings = new CardSwitchSettings((CardSwitchMode)frame.Data[0], frame.Data[1], frame.Data[2]);
        if (!settings.IsValid(hf)) throw new InvalidDataException("Invalid profile mode settings.");
        return (settings, BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(3)));
    }

    private async Task SetProfileModeAsync(int slot, bool hf, uint revision, CardSwitchSettings settings, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        if (!settings.IsValid(hf)) throw new ArgumentOutOfRangeException(nameof(settings));
        var cmd = hf ? Command.HfSetProfileMode : Command.LfSetProfileMode;
        if (!await HasCommandAsync(cmd, ct)) throw new NotSupportedException("Firmware does not support profile switching modes.");
        var request = new byte[8];
        request[0] = (byte)(slot - 1);
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), revision);
        request[5] = (byte)settings.Mode;
        request[6] = (byte)settings.TimingPrimary;
        request[7] = (byte)settings.SilenceSteps;
        await conn.SendExpectAsync(cmd, Status.Success, request, timeoutMs: 10000, ct: ct);
    }

    private async Task<CardProfilePosition?> GetProfilePositionAsync(int slot, Command command, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        if (!await HasCommandAsync(command, ct)) return null;
        var frame = await conn.SendExpectAsync(command, Status.Success, [(byte)(slot - 1)], ct: ct);
        if (frame.Data.Length != 9 || frame.Data[4] > 1) throw new InvalidDataException("Invalid profile position.");
        var selected = BinaryPrimitives.ReadUInt16BigEndian(frame.Data);
        var count = BinaryPrimitives.ReadUInt16BigEndian(frame.Data.AsSpan(2));
        StoredCardLists.ValidateSelection(count, selected);
        return new CardProfilePosition(selected, count, frame.Data[4] != 0, BinaryPrimitives.ReadUInt32BigEndian(frame.Data.AsSpan(5)));
    }

    public async Task<IReadOnlyList<HfProfilesSummary>?> GetHfProfilesSummaryAsync(CancellationToken ct = default)
    {
        if (!await HasCommandAsync(Command.HfGetProfilesSummary, ct)) return null;
        var frame = await conn.SendExpectAsync(Command.HfGetProfilesSummary, Status.Success, ct: ct);
        if (frame.Data.Length != 8 * 11) throw new InvalidDataException("Invalid HF profiles summary.");
        var result = new HfProfilesSummary[8];
        for (var slot = 0; slot < 8; slot++)
        {
            var entry = frame.Data.AsSpan(slot * 11, 11);
            var count = BinaryPrimitives.ReadUInt16BigEndian(entry);
            var selected = BinaryPrimitives.ReadUInt16BigEndian(entry[5..]);
            StoredCardLists.ValidateSelection(count, selected);
            var modeByte = entry[2];
            if (modeByte > (byte)CardSwitchMode.Manual)
                throw new InvalidDataException("Invalid HF profiles summary mode.");
            CardSwitchSettings sw;
            if (modeByte == (byte)CardSwitchMode.Manual && entry[3] == 0 && entry[4] == 0)
            {
                // Backwards compatibility with v1 profile summary that reported (2, 0, 0).
                sw = CardSwitchSettings.DefaultHf with { Mode = CardSwitchMode.Manual };
            }
            else
            {
                sw = new CardSwitchSettings((CardSwitchMode)modeByte, entry[3], entry[4]);
                if (!sw.IsValid(true)) throw new InvalidDataException("Invalid HF profiles summary timing.");
            }
            result[slot] = new HfProfilesSummary(count, selected, BinaryPrimitives.ReadUInt32BigEndian(entry[7..]), sw);
        }
        return result;
    }

    /// <summary>Populates HF profile counts and compact card headers + metadata (without reading full dumps) for every slot.</summary>
    public async Task ReadHfProfileSummariesAsync(IReadOnlyList<SlotInfo> slots, CancellationToken ct = default)
    {
        IReadOnlyList<HfProfilesSummary>? summaries;
        try { summaries = await GetHfProfilesSummaryAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException) { return; }
        if (summaries is null) return;
        var hasMeta = await SupportsProfileMetaAsync(true, ct).ConfigureAwait(false);
        foreach (var slot in slots)
        {
            if (slot.Index is < 1 or > 8) continue;
            var summary = summaries[slot.Index - 1];
            slot.HfProfileCount = summary.Count;
            slot.HfProfileSelectedIndex = summary.SelectedIndex;
            if (summary.Count == 0)
            {
                slot.HfProfileHeaders = [];
                continue;
            }
            try
            {
                var page = await ReadProfilePageAsync(slot.Index, true, 0, ct).ConfigureAwait(false);
                ProfileMetadata[]? meta = null;
                if (hasMeta && page.Stored && page.Count > 0)
                {
                    try { meta = (await ReadProfileMetaPageAsync(slot.Index, true, 0, ct).ConfigureAwait(false)).Entries; }
                    catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException) { }
                }
                var headers = new List<HfProfileHeader>(page.Entries.Length / 22);
                AppendHfHeaders(headers, page, meta);
                slot.HfProfileHeaders = headers.ToArray();
            }
            catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException)
            {
                slot.HfProfileHeaders = [];
            }
        }
    }

    /// <summary>Populates native LF profile summaries and metadata for slots backed by paginated LF storage.</summary>
    public async Task ReadLfProfileSummariesAsync(IReadOnlyList<SlotInfo> slots, CancellationToken ct = default)
    {
        if (!await SupportsManualLfProfilesAsync(ct).ConfigureAwait(false)) return;
        var hasMeta = await SupportsProfileMetaAsync(false, ct).ConfigureAwait(false);
        foreach (var slot in slots)
        {
            if (slot.Index is < 1 or > 8 || slot.LfType == TagSpecificType.Undefined)
            {
                slot.LfProfileCount = 0;
                slot.LfProfileSelectedIndex = 0;
                slot.LfProfileSummaries = [];
                continue;
            }
            try
            {
                var page = await ReadProfilePageAsync(slot.Index, false, 0, ct).ConfigureAwait(false);
                if (!page.Stored || page.Count == 0)
                {
                    slot.LfProfileCount = 0;
                    slot.LfProfileSelectedIndex = 0;
                    slot.LfProfileSummaries = [];
                    continue;
                }
                slot.LfProfileCount = page.Count;
                var selected = page.Selected;
                if (page.Count > 1 && page.Mode != CardSwitchMode.Manual)
                {
                    try
                    {
                        if (await GetLfProfilePositionAsync(slot.Index, ct).ConfigureAwait(false) is { } pos && pos.Count == page.Count)
                            selected = pos.SelectedIndex;
                    }
                    catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException) { }
                }
                slot.LfProfileSelectedIndex = selected;
                ProfileMetadata[]? meta = null;
                if (hasMeta)
                {
                    try { meta = (await ReadProfileMetaPageAsync(slot.Index, false, 0, ct).ConfigureAwait(false)).Entries; }
                    catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException) { }
                }
                var entries = new List<LfProfileSummary>(page.Entries.Length / 22);
                for (var offset = 0; offset + 22 <= page.Entries.Length; offset += 22)
                {
                    var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(page.Entries.AsSpan(offset));
                    var idSize = type.LfIdLength();
                    if (idSize is < 1 or > 16) continue;
                    var id = page.Entries.AsSpan(offset + 2, idSize).ToArray();
                    var freq = checked((int)BinaryPrimitives.ReadUInt32BigEndian(page.Entries.AsSpan(offset + 18)));
                    var idx = offset / 22;
                    var m = meta is not null && idx < meta.Length && !meta[idx].IsEmpty ? meta[idx] : null;
                    entries.Add(new LfProfileSummary(type, id, freq, m));
                }
                slot.LfProfileSummaries = entries.ToArray();
                if (selected >= 0 && selected < entries.Count)
                    slot.LfFrequencyHz = LfFrequencies.Normalize(entries[selected].FrequencyHz);
            }
            catch (Exception ex) when (ex is ChameleonException or InvalidDataException or NotSupportedException)
            {
                slot.LfProfileCount = 0;
                slot.LfProfileSelectedIndex = 0;
                slot.LfProfileSummaries = [];
            }
        }
    }

    private sealed record ProfileMetaPage(uint Revision, int Count, ProfileMetadata[] Entries);

    private async Task<ProfileMetaPage> ReadProfileMetaPageAsync(int slot, bool hf, int start, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        byte[] request = [(byte)(slot - 1), (byte)(start >> 8), (byte)start, StoredCardLists.PageCards];
        var response = await conn.SendExpectAsync(hf ? Command.HfGetProfileMeta : Command.LfGetProfileMeta,
            Status.Success, request, timeoutMs: 10000, ct: ct);
        var data = response.Data;
        if (data.Length < 9) throw new InvalidDataException("Invalid profile metadata response.");
        var revision = BinaryPrimitives.ReadUInt32BigEndian(data);
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        var returnedStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        var returned = data[8];
        if (returnedStart != start || start > count || returned != Math.Min(StoredCardLists.PageCards, count - start))
            throw new InvalidDataException("Invalid profile metadata page.");
        var entries = ProfileMetadata.DecodePage(data.AsSpan(9), returned);
        return new ProfileMetaPage(revision, count, entries);
    }

    private async Task<ProfileMetadata[]?> ReadAllProfileMetaAsync(int slot, bool hf, uint expectedRevision, int expectedCount, CancellationToken ct)
    {
        if (expectedCount == 0 || !await SupportsProfileMetaAsync(hf, ct)) return null;
        var all = new List<ProfileMetadata>(expectedCount);
        for (var start = 0; start < expectedCount; start += StoredCardLists.PageCards)
        {
            var page = await ReadProfileMetaPageAsync(slot, hf, start, ct);
            if (page.Revision != expectedRevision || page.Count != expectedCount)
                throw new ChameleonException("Profile metadata changed while reading.", Status.StateConflict);
            all.AddRange(page.Entries);
        }
        return all.ToArray();
    }

    public Task SetHfProfileMetaAsync(int slot, uint revision, IReadOnlyList<ProfileMetadata> metadata, CancellationToken ct = default) =>
        WriteProfilesExclusiveAsync(slot, true, () => WriteProfileMetaPagesAsync(slot, true, revision, metadata, ct), ct);

    public Task SetLfProfileMetaAsync(int slot, uint revision, IReadOnlyList<ProfileMetadata> metadata, CancellationToken ct = default) =>
        WriteProfilesExclusiveAsync(slot, false, () => WriteProfileMetaPagesAsync(slot, false, revision, metadata, ct), ct);

    private async Task WriteProfileMetaPagesAsync(int slot, bool hf, uint revision, IReadOnlyList<ProfileMetadata> metadata, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        var includeColor = await HasCommandAsync(Command.SetSlotColorMode, ct);
        var total = metadata.Count;
        for (var start = 0; start < Math.Max(1, total); start += StoredCardLists.PageCards)
        {
            var size = Math.Min(StoredCardLists.PageCards, total - start);
            var slice = size == 0 ? [] : metadata.Skip(start).Take(size).ToArray();
            var packed = ProfileMetadata.EncodePage(slice, includeColor);
            var request = new byte[10 + packed.Length];
            request[0] = (byte)(slot - 1);
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), revision);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(5), (ushort)total);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(7), (ushort)start);
            request[9] = (byte)size;
            packed.CopyTo(request, 10);
            await conn.SendExpectAsync(hf ? Command.HfSetProfileMeta : Command.LfSetProfileMeta, Status.Success,
                request, timeoutMs: 15000, ct: ct);
        }
    }

    private sealed record ProfilePage(uint Revision, int Count, int Selected, bool Stored, CardSwitchMode Mode, byte[] Entries);

    private static bool TryDecodeWireMode(byte wireMode, out bool stored, out CardSwitchMode mode)
    {
        switch (wireMode)
        {
            case 0:
                stored = false;
                mode = CardSwitchMode.PerField;
                return true;
            case StoredCardLists.ManualMode:
                stored = true;
                mode = CardSwitchMode.Manual;
                return true;
            case 0x10:
                stored = true;
                mode = CardSwitchMode.PerField;
                return true;
            case 0x11:
                stored = true;
                mode = CardSwitchMode.WhilePresent;
                return true;
            default:
                stored = false;
                mode = CardSwitchMode.PerField;
                return false;
        }
    }

    private async Task<ProfilePage> ReadProfilePageAsync(int slot, bool hf, int start, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        byte[] request = [(byte)(slot - 1), (byte)(start >> 8), (byte)start, StoredCardLists.PageCards];
        var response = await conn.SendExpectAsync(hf ? Command.HfGetSlotProfiles : Command.LfGetSlotProfiles,
            Status.Success, request, timeoutMs: 10000, ct: ct);
        var data = response.Data;
        if (data.Length < 12) throw new InvalidDataException("Invalid profile list response.");
        var count = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(4));
        var selected = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(6));
        var returnedStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(8));
        var returned = data[11];
        if (returnedStart != start || start > count || returned != Math.Min(StoredCardLists.PageCards, count - start) ||
            data.Length != 12 + returned * 22 || !TryDecodeWireMode(data[10], out var stored, out var mode))
            throw new InvalidDataException("Invalid profile list page.");
        StoredCardLists.ValidateSelection(count, selected);
        return new ProfilePage(BinaryPrimitives.ReadUInt32BigEndian(data), count, selected, stored, mode, data[12..]);
    }

    private static void AppendHfHeaders(List<HfProfileHeader> headers, ProfilePage page, ProfileMetadata[]? metadata)
    {
        for (var offset = 0; offset < page.Entries.Length; offset += 22)
        {
            var entry = page.Entries.AsSpan(offset, 22);
            var uidLength = entry[4];
            if (uidLength > 10) throw new InvalidDataException("Invalid HF profile UID.");
            var meta = metadata is not null && headers.Count < metadata.Length && !metadata[headers.Count].IsEmpty
                ? metadata[headers.Count] : null;
            headers.Add(new HfProfileHeader(BinaryPrimitives.ReadUInt16BigEndian(entry),
                (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(entry[2..]), entry.Slice(5, uidLength).ToArray(),
                entry.Slice(15, 2).ToArray(), entry[17], BinaryPrimitives.ReadUInt32BigEndian(entry[18..]), meta));
        }
    }

    public Task<HfProfileIndex?> GetHfProfileIndexAsync(int slot, CancellationToken ct = default) =>
        WithSlotLockAsync(() => GetHfProfileIndexCoreAsync(slot, ct), ct);

    private async Task<HfProfileIndex?> GetHfProfileIndexCoreAsync(int slot, CancellationToken ct)
    {
        if (!await SupportsManualHfProfilesAsync(ct)) return null;
        var first = await ReadProfilePageAsync(slot, true, 0, ct);
        var metadata = first.Stored ? await ReadAllProfileMetaAsync(slot, true, first.Revision, first.Count, ct) : null;
        var headers = new List<HfProfileHeader>(first.Count);
        for (var start = 0; start < first.Count; start += StoredCardLists.PageCards)
        {
            var page = start == 0 ? first : await ReadProfilePageAsync(slot, true, start, ct);
            CheckProfilePage(first, page);
            AppendHfHeaders(headers, page, metadata);
        }
        var mode = await GetProfileModeAsync(slot, true, ct);
        if (mode is { } info && info.Revision != first.Revision)
            throw new ChameleonException(Localization.Strings.Profiles_Changed, Status.StateConflict);
        var sw = mode?.Settings ?? CardSwitchSettings.DefaultHf with { Mode = first.Mode };
        var emulator = await GetSharedHfSettingsAsync(slot, ct);
        return new HfProfileIndex(headers.ToArray(), first.Selected, first.Revision, first.Stored, sw, emulator);
    }

    public Task<HfCardList?> GetHfProfilesAsync(int slot, CancellationToken ct = default) =>
        WithSlotLockAsync(async () =>
        {
            var index = await GetHfProfileIndexCoreAsync(slot, ct);
            if (index is null) return null;
            var cards = new List<StoredHfCard>(index.Cards.Length);
            foreach (var header in index.Cards)
            {
                var stored = await ReadHfProfileCoreAsync(slot, header, ct);
                cards.Add(index.Emulator is null ? stored : stored with { Card = HfCompactCodec.WithoutEmulatorSettings(stored.Card) });
            }
            return new HfCardList(cards.ToArray(), index.SelectedIndex, index.Revision, index.IsStored, index.Switch)
                { Emulator = index.Emulator };
        }, ct);

    public Task<StoredHfCard> ReadHfProfileAsync(int slot, HfProfileHeader header, uint revision, CancellationToken ct = default) =>
        WithSlotLockAsync(async () =>
        {
            if (await GetHfProfilePositionAsync(slot, ct) is { } position && position.Revision != revision)
                throw new ChameleonException(Localization.Strings.Profiles_Changed, Status.StateConflict);
            return await ReadHfProfileCoreAsync(slot, header, ct);
        }, ct);

    private async Task<StoredHfCard> ReadHfProfileCoreAsync(int slot, HfProfileHeader header, CancellationToken ct)
    {
        // The summary includes the 12-byte FDS record overhead.
        if (header.FlashBytes < 12 + 14 || header.FlashBytes > 12 + HfCompactCodec.MaxRecordBytes)
            throw new InvalidDataException("Invalid HF profile size.");
        var total = (int)header.FlashBytes - 12;
        var key = header.Key;
        byte[] request = [(byte)(slot - 1), (byte)(key >> 8), (byte)key, 0, 0, 0, 0];
        var result = new byte[total];
        for (var offset = 0; offset < total; offset += 1024)
        {
            var size = Math.Min(1024, total - offset);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(3), (ushort)offset);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(5), (ushort)size);
            var response = await conn.SendExpectAsync(Command.HfReadProfile, Status.Success, request, ct: ct);
            if (response.Data.Length != size + 2 || BinaryPrimitives.ReadUInt16BigEndian(response.Data) != total)
                throw new InvalidDataException("Invalid HF profile chunk.");
            response.Data.AsSpan(2).CopyTo(result.AsSpan(offset));
        }
        var card = HfCompactCodec.Decode(result);
        if (card.Type != header.Type || !card.Uid.AsSpan().SequenceEqual(header.Uid))
            throw new ChameleonException(Localization.Strings.Profiles_Changed, Status.StateConflict);
        return new StoredHfCard(key, card, header.Meta);
    }

    public Task<LfCardList?> GetLfProfilesAsync(int slot, CancellationToken ct = default) =>
        WithSlotLockAsync(() => GetLfProfilesCoreAsync(slot, ct), ct);

    private async Task<LfCardList?> GetLfProfilesCoreAsync(int slot, CancellationToken ct)
    {
        if (!await SupportsManualLfProfilesAsync(ct)) return null;
        var first = await ReadProfilePageAsync(slot, false, 0, ct);
        if (!first.Stored) return null;
        var cards = new List<LfCycleCard>(first.Count);
        for (var start = 0; start < first.Count; start += StoredCardLists.PageCards)
        {
            var page = start == 0 ? first : await ReadProfilePageAsync(slot, false, start, ct);
            CheckProfilePage(first, page);
            for (var offset = 0; offset < page.Entries.Length; offset += 22)
            {
                var type = (TagSpecificType)BinaryPrimitives.ReadUInt16BigEndian(page.Entries.AsSpan(offset));
                var idSize = type.LfIdLength();
                if (idSize is < 1 or > 16) throw new InvalidDataException("Invalid LF profile type.");
                var frequency = checked((int)BinaryPrimitives.ReadUInt32BigEndian(page.Entries.AsSpan(offset + 18)));
                if (frequency is < 100000 or > 160000) throw new InvalidDataException("Invalid LF profile frequency.");
                var card = new LfCycleCard(type, page.Entries.AsSpan(offset + 2, idSize).ToArray(), frequency);
                if (!card.IsValid) throw new InvalidDataException("Invalid LF profile.");
                cards.Add(card);
            }
        }
        ProfileMetadata[]? meta = first.Count > 0
            ? await ReadAllProfileMetaAsync(slot, false, first.Revision, first.Count, ct)
            : null;
        if (meta is not null && meta.All(m => m.IsEmpty)) meta = null;
        var sw = await GetProfileModeAsync(slot, false, ct) is { } modeInfo
            ? modeInfo.Settings
            : CardSwitchSettings.DefaultLf with { Mode = first.Mode };
        return new LfCardList(cards.ToArray(), first.Selected, first.Revision, sw, meta);
    }

    private static void CheckProfilePage(ProfilePage first, ProfilePage page)
    {
        if (page.Count != first.Count || page.Selected != first.Selected || page.Revision != first.Revision || page.Stored != first.Stored)
            throw new ChameleonException("Profile list changed while reading.", Status.StateConflict);
    }

    private async Task<ushort> WriteHfProfileAsync(int slot, HfCompactCard card, CancellationToken ct)
    {
        var encoded = HfCompactCodec.Encode(card);
        ushort key = 0;
        for (var offset = 0; offset < encoded.Length; offset += 1024)
        {
            var size = Math.Min(1024, encoded.Length - offset);
            var request = new byte[7 + size];
            request[0] = (byte)(slot - 1);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(1), key);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(3), (ushort)encoded.Length);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(5), (ushort)offset);
            encoded.AsSpan(offset, size).CopyTo(request.AsSpan(7));
            var response = await conn.SendExpectAsync(Command.HfWriteProfile, Status.Success, request, timeoutMs: 10000, ct: ct);
            if (response.Data.Length != 2) throw new InvalidDataException("Invalid HF upload acknowledgement.");
            var allocated = BinaryPrimitives.ReadUInt16BigEndian(response.Data);
            if (allocated < 0x10 || allocated >= 0x4000 || (key != 0 && key != allocated))
                throw new InvalidDataException("Invalid HF upload key.");
            key = allocated;
        }
        return key;
    }

    public Task SetHfProfilesAsync(int slot, HfCardList list, CancellationToken ct = default) =>
        SetHfProfilesWithResultAsync(slot, list, stats: null, ct);

    public Task<(uint Revision, ushort[] Keys)> SetHfProfilesWithResultAsync(int slot, HfCardList list,
        DeviceStorageStats? stats = null, CancellationToken ct = default) =>
        WriteProfilesExclusiveAsync(slot, true, async () =>
        {
            var cards = list.Cards.Select(card => new HfProfileWrite(card.Key, card.Card, card.Meta)).ToArray();
            var settings = list.Emulator;
            var shared = settings is null ? null : await GetSharedHfSettingsAsync(slot, ct);
            if (shared is null && settings is not null)
            {
                // Restore a slot-wide backup on older firmware by materializing its settings in each record.
                for (var i = 0; i < cards.Length; i++)
                {
                    var card = cards[i].Card!;
                    var updated = settings.Mf1 is { } mf1 && card.Type.IsMifareClassic()
                        ? HfCompactCodec.WithMf1Settings(card, mf1)
                        : settings.Mf0 is { } mf0 && card.Type.IsUltralight()
                            ? HfCompactCodec.WithMf0Settings(card, mf0) : card;
                    if (updated != card) cards[i] = cards[i] with { Key = 0, Card = updated };
                }
            }
            var result = await SetHfProfilesCoreAsync(slot, cards, list.SelectedIndex, list.Revision, list.Switch, stats, ct);
            if (shared is not null && settings is not null)
            {
                var changed = new SlotEmulatorSettings(settings.Mf1 == shared.Mf1 ? null : settings.Mf1,
                    settings.Mf0 == shared.Mf0 ? null : settings.Mf0);
                await ApplyEmulatorSettingsAsync(slot, changed, ct);
            }
            return result;
        }, ct);

    public Task<(uint Revision, ushort[] Keys)> SetHfProfileEntriesAsync(int slot, HfProfileWrite[] cards,
        int selectedIndex, uint revision, CardSwitchSettings? settings, DeviceStorageStats? stats, CancellationToken ct = default) =>
        WriteProfilesExclusiveAsync(slot, true, () => SetHfProfilesCoreAsync(slot, cards, selectedIndex, revision, settings, stats, ct), ct);

    private async Task<(uint Revision, ushort[] Keys)> SetHfProfilesCoreAsync(int slot, HfProfileWrite[] cards,
        int selectedIndex, uint revision, CardSwitchSettings? settings, DeviceStorageStats? prefetchedStats, CancellationToken ct)
    {
        if (cards.Any(card => card.Key == 0 && card.Card is null))
            throw new ArgumentException("New HF records require card data.", nameof(cards));
        ValidateProfileSlot(slot);
        StoredCardLists.ValidateSelection(cards.Length, selectedIndex);
        if (!await SupportsManualHfProfilesAsync(ct)) throw new NotSupportedException("Firmware does not support stored HF profiles.");
        var current = await ReadProfilePageAsync(slot, true, 0, ct);
        if (current.Revision != revision)
            throw new ChameleonException(ChameLab.Localization.Strings.Profiles_Changed, Status.StateConflict);
        await CheckProfileBudgetAsync(slot, true, current,
            cards.Select(profile => new byte[] { (byte)(profile.Key >> 8), (byte)profile.Key }).ToArray(),
            cards.Where(profile => profile.Key == 0).Select(profile => HfCompactCodec.Encode(profile.Card!).Length).ToArray(),
            prefetchedStats, ct);
        var keys = new ushort[cards.Length];
        for (var i = 0; i < keys.Length; i++)
            keys[i] = cards[i].Key != 0 ? cards[i].Key : await WriteHfProfileAsync(slot, cards[i].Card!, ct);
        if (keys.Distinct().Count() != keys.Length) throw new ArgumentException("Each profile must have a distinct storage key.");
        await WriteProfilePagesAsync(slot, true, revision, selectedIndex, keys.Length, start =>
        {
            var size = Math.Min(StoredCardLists.PageCards, keys.Length - start);
            var page = new byte[size * 2];
            for (var i = 0; i < size; i++) BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(i * 2), keys[start + i]);
            return page;
        }, ct);
        var rev = revision + 1;
        if (cards.Length > 0 && cards.Any(c => c.Meta is { IsEmpty: false }) && await SupportsProfileMetaAsync(true, ct))
        {
            var meta = cards.Select(c => c.Meta ?? ProfileMetadata.Empty).ToArray();
            await WriteProfileMetaPagesAsync(slot, true, rev, meta, ct);
            rev++;
        }
        if (settings is { } sw && await SupportsProfileModeAsync(true, ct))
        {
            await SetProfileModeAsync(slot, true, rev, sw, ct);
            rev++;
        }
        return (rev, keys);
    }

    public Task SetLfProfilesAsync(int slot, LfCardList list, CancellationToken ct = default) =>
        SetLfProfilesWithResultAsync(slot, list, stats: null, ct);

    public Task<uint> SetLfProfilesWithResultAsync(int slot, LfCardList list,
        DeviceStorageStats? stats = null, CancellationToken ct = default) =>
        WriteProfilesExclusiveAsync(slot, false, () => SetLfProfilesCoreAsync(slot, list, stats, ct), ct);

    private async Task<uint> SetLfProfilesCoreAsync(int slot, LfCardList list,
        DeviceStorageStats? prefetchedStats, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        StoredCardLists.ValidateSelection(list.Cards.Length, list.SelectedIndex);
        if (list.Cards.Any(card => !card.IsValid)) throw new ArgumentException("Invalid LF profiles.", nameof(list));
        if (!await SupportsManualLfProfilesAsync(ct)) throw new NotSupportedException("Firmware does not support stored LF profiles.");
        var current = await ReadProfilePageAsync(slot, false, 0, ct);
        if (current.Revision != list.Revision)
            throw new ChameleonException(ChameLab.Localization.Strings.Profiles_Changed, Status.StateConflict);
        byte[] EncodeEntry(LfCycleCard card)
        {
            var entry = new byte[22];
            BinaryPrimitives.WriteUInt16BigEndian(entry, (ushort)card.Type);
            card.Id.CopyTo(entry, 2);
            BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(18), (uint)card.EffectiveFrequencyHz);
            return entry;
        }
        await CheckProfileBudgetAsync(slot, false, current, list.Cards.Select(EncodeEntry).ToArray(), [], prefetchedStats, ct);
        await WriteProfilePagesAsync(slot, false, list.Revision, list.SelectedIndex, list.Cards.Length, start =>
        {
            var size = Math.Min(StoredCardLists.PageCards, list.Cards.Length - start);
            var page = new byte[size * 22];
            for (var i = 0; i < size; i++)
            {
                var card = list.Cards[start + i];
                BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(i * 22), (ushort)card.Type);
                card.Id.CopyTo(page, i * 22 + 2);
                BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(i * 22 + 18), (uint)card.EffectiveFrequencyHz);
            }
            return page;
        }, ct);
        var rev = list.Revision + 1;
        if (list.Cards.Length > 0 && list.Metadata is { Length: > 0 } rawMeta &&
            rawMeta.Any(m => !m.IsEmpty) && await SupportsProfileMetaAsync(false, ct))
        {
            var meta = Enumerable.Range(0, list.Cards.Length)
                .Select(i => i < rawMeta.Length ? rawMeta[i] : ProfileMetadata.Empty).ToArray();
            await WriteProfileMetaPagesAsync(slot, false, rev, meta, ct);
            rev++;
        }
        if (list.Switch is { } sw && await SupportsProfileModeAsync(false, ct))
        {
            await SetProfileModeAsync(slot, false, rev, sw, ct);
            rev++;
        }
        return rev;
    }

    private async Task CheckProfileBudgetAsync(int slot, bool hf, ProfilePage current,
        IReadOnlyList<byte[]> pending, IReadOnlyList<int> newCardSizes, DeviceStorageStats? prefetchedStats, CancellationToken ct)
    {
        if (!await HasCommandAsync(Command.GetStorageStats, ct)) return;
        DeviceStorageStats? stats = prefetchedStats;
        if (stats is null)
        {
            try { stats = await GetStorageStatsAsync(ct); }
            catch (Exception ex) when (ex is ChameleonException or InvalidDataException) { return; }
        }
        if (stats is null) return;
        var previous = new List<byte[]>(current.Count);
        for (var start = 0; start < current.Count; start += StoredCardLists.PageCards)
        {
            var page = start == 0 ? current : await ReadProfilePageAsync(slot, hf, start, ct);
            CheckProfilePage(current, page);
            for (var offset = 0; offset < page.Entries.Length; offset += 22)
                previous.Add(page.Entries.AsSpan(offset, hf ? 2 : 22).ToArray());
        }
        var pages = StorageBudgetCalculator.ProfilePages(previous, pending, current.Stored);
        var budget = StorageBudgetCalculator.Calculate(stats, [.. pages.PayloadSizes, .. newCardSizes], 0);
        if (budget.Fit == StorageFit.Insufficient)
            throw new ChameleonException(ChameLab.Localization.Strings.Profiles_Insufficient, Status.FlashFull);
    }

    private async Task WriteProfilePagesAsync(int slot, bool hf, uint revision, int selected, int total,
        Func<int, byte[]> readPage, CancellationToken ct)
    {
        for (var start = 0; start < Math.Max(1, total); start += StoredCardLists.PageCards)
        {
            var page = readPage(start);
            var request = new byte[12 + page.Length];
            request[0] = (byte)(slot - 1);
            BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), revision);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(5), (ushort)total);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(7), (ushort)selected);
            BinaryPrimitives.WriteUInt16BigEndian(request.AsSpan(9), (ushort)start);
            request[11] = (byte)(page.Length / (hf ? 2 : 22));
            page.CopyTo(request, 12);
            await conn.SendExpectAsync(hf ? Command.HfSetSlotProfiles : Command.LfSetSlotProfiles, Status.Success,
                request, timeoutMs: 15000, ct: ct);
        }
    }

    public async Task SelectHfProfileAsync(int slot, uint revision, int index, CancellationToken ct = default) =>
        await SelectProfileAsync(slot, true, revision, index, ct);

    public async Task SelectLfProfileAsync(int slot, uint revision, int index, CancellationToken ct = default) =>
        await SelectProfileAsync(slot, false, revision, index, ct);

    private async Task SelectProfileAsync(int slot, bool hf, uint revision, int index, CancellationToken ct)
    {
        ValidateProfileSlot(slot);
        if (index is < 0 or > ushort.MaxValue) throw new ArgumentOutOfRangeException(nameof(index));
        byte[] request = [(byte)(slot - 1), 0, 0, 0, 0, (byte)(index >> 8), (byte)index];
        BinaryPrimitives.WriteUInt32BigEndian(request.AsSpan(1), revision);
        await conn.SendExpectAsync(hf ? Command.HfSelectProfile : Command.LfSelectProfile, Status.Success,
            request, timeoutMs: 10000, ct: ct);
    }

    private Task WriteProfilesExclusiveAsync(int slot, bool hf, Func<Task> write, CancellationToken ct) =>
        WriteProfilesExclusiveAsync<int>(slot, hf, async () => { await write(); return 0; }, ct);

    private Task<T> WriteProfilesExclusiveAsync<T>(int slot, bool hf, Func<Task<T>> write, CancellationToken ct) =>
        WithSlotLockAsync(async () =>
        {
            ValidateProfileSlot(slot);
            if (!await HasCommandAsync(Command.DiscardProfileStaging, ct)) throw new NotSupportedException("Firmware does not support manual profile transactions.");
            byte[] request = [(byte)(slot - 1), (byte)(hf ? TagSenseType.Hf : TagSenseType.Lf)];
            await conn.SendExpectAsync(Command.DiscardProfileStaging, Status.Success, request, timeoutMs: 15000, ct: ct);
            try { return await write(); }
            catch
            {
                if (!conn.IsClosed)
                {
                    try { await conn.SendExpectAsync(Command.DiscardProfileStaging, Status.Success, request, timeoutMs: 15000, ct: CancellationToken.None); }
                    catch { /* Reboot cleanup reclaims an interrupted upload after a lost transport. */ }
                }
                throw;
            }
        }, ct);

    private static void ValidateProfileSlot(int slot)
    {
        if (slot is < 1 or > 8) throw new ArgumentOutOfRangeException(nameof(slot));
    }
}
