using System.Globalization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

/// <summary>One bounded capture session per invocation; cleanup runs before the host releases device ownership.</summary>
internal sealed partial class PluginMifareApi(PluginHost host, Func<string, ChameleonClient> device,
    Action<string> demand, Action<string> log) : IAsyncDisposable
{
    private Mfkey32Session? _session;
    private IReadOnlyList<KnownMifareKey>? _trialKeys;
    private bool _committed;
    public Action<MifareProgress>? UploadProgress { private get; set; }
    public Action<KeyRecoveryProgress>? RecoveryProgress { private get; set; }

    public LuaTable CreateTable() => new()
    {
        ["read_1k"] = new LuaFunction(Read1KAsync),
        ["read_block"] = new LuaFunction(ReadBlockAsync),
        ["auto_read"] = new LuaFunction(AutoReadAsync),
        ["attack"] = new LuaFunction(AttackAsync),
        ["prepare_1k"] = new LuaFunction(async (context, ct) =>
        {
            var client = device(PluginPermissions.DeviceWrite);
            demand(PluginPermissions.DeviceRead);
            if (_session is not null) throw new InvalidOperationException("Only one MIFARE capture may be prepared per plugin invocation.");
            var slot = Integer(context.GetArgument<double>(0), 1, 8, "Slot");
            var uid = Uid(context.GetArgument<string>(1));
            var capabilities = await client.GetCapabilitiesAsync(ct).ConfigureAwait(false);
            Command[] required = [Command.Mf1SetDetectionEnable, Command.Mf1GetDetectionCount, Command.Mf1GetDetectionLog];
            if (capabilities.Count > 0 && required.Any(c => !capabilities.Contains((ushort)c)))
                throw new NotSupportedException("This firmware does not support MIFARE Classic nonce capture.");
            var card = CreateCard(uid);
            if (context.HasArgument(2) && context.GetArgument<LuaTable>(2)["uid_in_block1"].TryRead<bool>(out var copyUid) && copyUid)
                uid.CopyTo(card.Data[1], 0);
            _session = new Mfkey32Session(client, card);
            // No existing-slot candidates: this operation deliberately replaces the selected HF card.
            await _session.PrepareSlotAsync(slot, [], new UploadReporter(p => UploadProgress?.Invoke(p)), ct).ConfigureAwait(false);
            return context.Return(new LuaTable { ["uid"] = Convert.ToHexString(uid), ["slot"] = slot });
        }),
        ["poll"] = new LuaFunction(async (context, ct) =>
        {
            var status = await PollAsync(ct).ConfigureAwait(false);
            return context.Return(new LuaTable
            {
                ["nonces"] = status.Nonces,
                ["ready_groups"] = status.ReadyGroups,
            });
        }),
        ["recover"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.Mfkey32);
            device(PluginPermissions.DeviceRead);
            var session = Session();
            var engine = host.KeyRecovery ?? throw new NotSupportedException("Key recovery is unavailable in this host.");
            if (session.CapturedLogs.Count > 1024) throw new InvalidOperationException("Plugin nonce capture is limited to 1024 distinct authentications.");
            if (!Mfkey32Session.HasRecoverablePair(session.CapturedLogs))
                throw new InvalidOperationException("Capture at least two distinct authentications for the same UID, block, and key type before recovering keys.");
            var found = await Mfkey32Recovery.RecoverAllAsync(session.CapturedLogs, engine, ct,
                onRecovered: item => log($"Recovered sector {MifareClassic.SectorOfBlock(item.Log.Block)} key {item.Log.KeyChar}.")).ConfigureAwait(false);
            var table = new LuaTable();
            var index = 1;
            foreach (var (record, key) in found.DistinctBy(item => (MifareClassic.SectorOfBlock(item.Log.Block), item.Log.KeyType, item.Key)))
                table[index++] = new LuaTable
                {
                    ["sector"] = MifareClassic.SectorOfBlock(record.Block),
                    ["key_type"] = record.KeyChar.ToString(),
                    ["key"] = key.ToString("X12", CultureInfo.InvariantCulture),
                };
            return context.Return(table);
        }),
        ["trial"] = new LuaFunction(async (context, ct) =>
        {
            await ApplyTrialAsync(ReadKeys(context.GetArgument<LuaTable>(0)), ct).ConfigureAwait(false);
            return context.Return();
        }),
        ["commit"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.LibraryWrite);
            demand(PluginPermissions.KnownKeysWrite);
            var client = device(PluginPermissions.DeviceWrite);
            demand(PluginPermissions.DeviceRead);
            var save = host.SaveCard ?? throw new NotSupportedException("Card storage is unavailable in this host.");
            var remember = host.RememberMifareKeys ?? throw new NotSupportedException("Known-key storage is unavailable in this host.");
            var name = context.GetArgument<string>(0);
            if (string.IsNullOrWhiteSpace(name) || name.Length > 100) throw new ArgumentException("Card names must contain 1-100 characters.");
            if (_committed || _trialKeys is not { } keys) throw new InvalidOperationException("Apply and confirm a trial before saving enrollment.");
            var session = Session();
            await client.SetActiveSlotAsync(session.SelectedSlot, ct).ConfigureAwait(false);
            var card = session.Card.Clone();
            card.Name = name;
            card.Data.Clear();
            // Read back the winning image so successful reader writes are retained in the saved card.
            for (var block = 0; block < 64; block += 16)
            {
                var data = await client.Mf1ReadEmuBlockDataAsync(block, 16, ct).ConfigureAwait(false);
                if (data.Length != 256) throw new IOException("Incomplete enrollment image readback. The card was not saved.");
                for (var offset = 0; offset < data.Length; offset += 16) card.Data.Add(data[offset..(offset + 16)]);
            }
            var finalKeys = keys.Select(k => new KnownMifareKey(k.Sector, k.KeyType,
                card.Data[k.Sector * 4 + 3].AsSpan(k.KeyType == MfKeyType.A ? 0 : 10, 6).ToArray())).ToArray();
            await client.SetMf1DetectionEnableAsync(false, ct).ConfigureAwait(false);
            await client.SetMf1WriteModeAsync(EmulatorWriteMode.Normal, ct).ConfigureAwait(false);
            await client.SaveSlotConfigAsync(ct).ConfigureAwait(false);
            await save(card, ct).ConfigureAwait(false);
            await remember(card.Uid, finalKeys, ct).ConfigureAwait(false);
            _committed = true;
            var savedKeys = new LuaTable();
            for (var i = 0; i < finalKeys.Length; i++) savedKeys[i + 1] = Convert.ToHexString(finalKeys[i].Key);
            return context.Return(new LuaTable { ["card_id"] = card.Id, ["uid"] = Convert.ToHexString(card.Uid),
                ["saved_records"] = finalKeys.Length, ["keys"] = savedKeys });
        }),
    };

    public async Task ApplyTrialAsync(IReadOnlyList<KnownMifareKey> keys, CancellationToken ct)
    {
        var client = device(PluginPermissions.DeviceWrite);
        demand(PluginPermissions.DeviceRead);
        var session = Session();
        if (_committed) throw new InvalidOperationException("Enrollment is already saved.");
        if (keys.Count == 0 || keys.Select(k => (k.Sector, k.KeyType)).Distinct().Count() != keys.Count)
            throw new ArgumentException("A trial must contain exactly one key per supplied sector/key-type position.");
        _trialKeys = null;
        await client.SetActiveSlotAsync(session.SelectedSlot, ct).ConfigureAwait(false);
        await client.SetMf1DetectionEnableAsync(false, ct).ConfigureAwait(false);
        await client.SetMf1WriteModeAsync(EmulatorWriteMode.Normal, ct).ConfigureAwait(false);
        // Restore payload blocks too, so writes made by an unsuccessful reader trial cannot leak into the next.
        var blocks = session.Card.Data.Select(b => b.ToArray()).ToArray();
        ApplyKeys(blocks, keys);
        for (var block = 0; block < 64; block += 16)
        {
            await client.Mf1WriteEmuBlockDataAsync(block, blocks.Skip(block).Take(16).SelectMany(b => b).ToArray(), ct).ConfigureAwait(false);
            UploadProgress?.Invoke(new(block + 16, 64, block + 16));
        }
        await client.SetDeviceModeAsync(DeviceMode.Tag, ct).ConfigureAwait(false);
        _trialKeys = keys;
    }

    public async Task<PluginProgressState> PollAsync(CancellationToken ct)
    {
        device(PluginPermissions.DeviceRead);
        var session = Session();
        await session.PollLogsAsync(ct).ConfigureAwait(false);
        if (session.CapturedLogs.Count > 1024) throw new InvalidOperationException("Plugin nonce capture is limited to 1024 distinct authentications.");
        var groups = Mfkey32Session.SummarizeLogs(session.CapturedLogs);
        return new()
        {
            Nonces = session.CapturedLogs.Count,
            ReadyGroups = groups.Count(g => g.IsReady),
            Groups = groups,
        };
    }

    public LuaTable CreateKnownKeysTable() => new()
    {
        ["remember_mifare"] = new LuaFunction(async (context, ct) =>
        {
            demand(PluginPermissions.KnownKeysWrite);
            var remember = host.RememberMifareKeys ?? throw new NotSupportedException("Known-key storage is unavailable in this host.");
            var uid = Uid(context.GetArgument<string>(0));
            var rows = context.GetArgument<LuaTable>(1);
            var unique = ReadKeys(rows).DistinctBy(k => (k.Sector, k.KeyType, Convert.ToHexString(k.Key))).ToArray();
            await remember(uid, unique, ct).ConfigureAwait(false);
            return context.Return(unique.Length);
        }),
    };

    internal static IReadOnlyList<KnownMifareKey> ReadKeys(LuaTable rows, int maxSector = 15, int maxCount = 64)
    {
        var entries = rows.Take(maxCount + 1).ToArray();
        if (entries.Length < 1 || entries.Length > maxCount || entries.Any(p => !p.Key.TryRead<double>(out var key)
            || key < 1 || key > entries.Length || key != Math.Truncate(key)))
            throw new ArgumentException($"Expected a contiguous array of 1-{maxCount} recovered key records.");
        var keys = new List<KnownMifareKey>();
        for (var i = 1; i <= entries.Length; i++)
        {
            if (!rows[i].TryRead<LuaTable>(out var row) || !row["sector"].TryRead<double>(out var sector)
                || !row["key_type"].TryRead<string>(out var keyType) || keyType is not ("A" or "B")
                || !row["key"].TryRead<string>(out var keyHex) || keyHex.Length != 12)
                throw new ArgumentException("Key records require sector, key_type (A/B), and a 12-digit hexadecimal key.");
            var key = Convert.FromHexString(keyHex);
            keys.Add(new(Integer(sector, 0, maxSector, "Sector"), keyType == "A" ? MfKeyType.A : MfKeyType.B, key));
        }
        return keys;
    }

    private static void ApplyKeys(IReadOnlyList<byte[]> blocks, IReadOnlyList<KnownMifareKey> keys)
    {
        foreach (var key in keys) key.Key.CopyTo(blocks[key.Sector * 4 + 3], key.KeyType == MfKeyType.A ? 0 : 10);
    }

    internal static CardSave CreateCard(byte[] uid)
    {
        if (uid.Length is not (4 or 7) || uid.Length == 4 && uid[0] == 0x88)
            throw new ArgumentException("MFC1K requires a 4- or 7-byte UID; a 4-byte UID cannot start with the cascade marker 88.");
        byte[] atqa = uid.Length == 7 ? [0x44, 0x00] : [0x04, 0x00];
        return new CardSave
        {
            Name = "Lua MFC1K " + Convert.ToHexString(uid),
            Tag = TagSpecificType.Mifare1024,
            Uid = uid.ToArray(),
            Sak = 0x08,
            Atqa = atqa,
            Data = BlankMemory.Create(TagSpecificType.Mifare1024, uid, 0x08, atqa),
            Extra = new() { MifareInfo = new(MifareClassicType.Classic1K, MifareClassicPrngType.Weak, null, null) },
        };
    }

    private static byte[] Uid(string hex)
    {
        if (hex.Length is not (8 or 14)) throw new ArgumentException("MFC1K UID must contain 8 or 14 hexadecimal digits.");
        var bytes = Convert.FromHexString(hex);
        if (bytes.Length == 4 && bytes[0] == 0x88) throw new ArgumentException("A 4-byte UID cannot start with the cascade marker 88.");
        return bytes;
    }

    private static int Integer(double value, int min, int max, string name) =>
        double.IsFinite(value) && value >= min && value <= max && value == Math.Truncate(value)
            ? (int)value : throw new ArgumentException($"{name} must be an integer from {min} to {max}.");

    private Mfkey32Session Session() => _session ?? throw new InvalidOperationException("Prepare an MFC1K capture before polling or recovering keys.");

    public async ValueTask DisposeAsync()
    {
        if (_session is not { NeedsRestore: true } session) return;
        if (!await session.RestoreAsync().ConfigureAwait(false) && !session.Client.Connection.IsClosed)
            throw new IOException("Could not restore the previous slot, mode, and detection settings. Check the device state before continuing.");
    }

    private sealed class UploadReporter(Action<MifareProgress> report) : IProgress<MifareProgress>
    {
        public void Report(MifareProgress value) => report(value);
    }
}
