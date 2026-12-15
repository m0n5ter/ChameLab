using System.Globalization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services;
using Lua;

namespace ChameLab.Plugins;

internal sealed partial class PluginMifareApi
{
    private async ValueTask<int> AutoReadAsync(LuaFunctionExecutionContext context, CancellationToken ct)
    {
        demand(PluginPermissions.DeviceRecovery);
        demand(PluginPermissions.DeviceWrite);
        var client = device(PluginPermissions.DeviceRead);
        if (_session is not null)
            throw new InvalidOperationException("Run reader auto-read in a separate invocation from nonce capture.");

        var options = context.HasArgument(0) && context.GetArgument(0).Type != LuaValueType.Nil
            ? context.GetArgument<LuaTable>(0)
            : new LuaTable();

        var dictionaryIds = ReadStringArray(options["dictionary_ids"], "dictionary_ids", 4096, 80);
        var explicitKeys = ReadHexKeys(options["keys"]);
        var useBuiltinKeys = OptionalBool(options, "use_builtin_keys", fallback: true);
        var useKnownKeys = OptionalBool(options, "use_known_keys", fallback: false);
        var rememberKeys = OptionalBool(options, "remember_keys", fallback: false);
        var saveCard = OptionalBool(options, "save_card", fallback: false);

        if (dictionaryIds.Count > 0 || useKnownKeys) demand(PluginPermissions.LibraryRead);
        if (rememberKeys) demand(PluginPermissions.KnownKeysWrite);
        if (saveCard) demand(PluginPermissions.LibraryWrite);

        var seed = options["seed"].Type == LuaValueType.Nil
            ? []
            : ReadKeys(options["seed"].Read<LuaTable>(), maxSector: 39, maxCount: 80);

        var searchMethod = OptionalString(options, "search_method", "one-sector") switch
        {
            "single-key" => MifareKeySearchMethod.SingleKey,
            "all-sectors" => MifareKeySearchMethod.AllSectors,
            "one-sector" => MifareKeySearchMethod.OneSector,
            _ => throw new ArgumentException("search_method must be single-key, all-sectors, or one-sector."),
        };
        var searchStart = OptionalString(options, "start", "beginning") switch
        {
            "beginning" => MifareKeySearchStart.Beginning,
            "selected" => MifareKeySearchStart.Selected,
            _ => throw new ArgumentException("start must be beginning or selected."),
        };
        var selectedSector = options["selected_sector"].Type == LuaValueType.Nil
            ? 0
            : Integer(options["selected_sector"].Read<double>(), 0, 39, "selected_sector");
        var searchOrder = OptionalString(options, "order", "sequential") switch
        {
            "sequential" => MifareKeySearchOrder.Sequential,
            "random" => MifareKeySearchOrder.Random,
            _ => throw new ArgumentException("order must be sequential or random."),
        };

        var cardName = options["card_name"].Type == LuaValueType.Nil
            ? null
            : options["card_name"].Read<string>();
        if (cardName is not null && (string.IsNullOrWhiteSpace(cardName) || cardName.Length > 100))
            throw new ArgumentException("Card names must contain 1-100 characters.");
        var cardFolder = options["card_folder"].Type == LuaValueType.Nil
            ? ""
            : FolderPath.Normalize(options["card_folder"].Read<string>());

        Func<byte[], IReadOnlyList<KnownMifareKey>, CancellationToken, Task>? remember = null;
        if (rememberKeys)
        {
            remember = host.RememberMifareKeys ?? throw new NotSupportedException("Known-key storage is unavailable in this host.");
            if (host.PrepareKnownKeys is { } prepareKnown) await prepareKnown(ct).ConfigureAwait(false);
        }

        Func<CardSave, CancellationToken, Task>? save = null;
        if (saveCard)
        {
            save = host.SaveCard ?? throw new NotSupportedException("Card storage is unavailable in this host.");
            if (host.PrepareLibraryWrite is { } prepareLib) await prepareLib(ct).ConfigureAwait(false);
        }

        IReadOnlyList<byte[]> dictKeys = [];
        if (dictionaryIds.Count > 0)
        {
            var getDictKeys = host.GetMifareDictionaryKeys
                ?? throw new NotSupportedException("Dictionary storage is unavailable in this host.");
            dictKeys = await getDictKeys(dictionaryIds, ct).ConfigureAwait(false);
        }

        var mode = await client.GetDeviceModeAsync(ct).ConfigureAwait(false);
        var switchMode = mode != DeviceMode.Reader;
        var completed = false;
        try
        {
            if (switchMode) await client.SetDeviceModeAsync(DeviceMode.Reader, ct).ConfigureAwait(false);
            var tags = await client.Hf14aScanAsync(ct).ConfigureAwait(false);
            if (tags.Count != 1)
                throw new InvalidOperationException("Present one MIFARE Classic card and keep it on the antenna.");

            var tag = tags[0];
            var detectedType = await client.DetectMifareClassicTypeAsync(ct).ConfigureAwait(false);
            if (detectedType is null && !CardFormats.GuessHfType(tag.Sak, tag.Atqa).IsMifareClassic())
                throw new InvalidOperationException("Present one MIFARE Classic card (Mini, 1K, 2K, or 4K) and keep it on the antenna.");

            var type = detectedType ?? MifareClassic.FromSak(tag.Sak);
            var dump = new MifareDump(type, tag.Uid, tag.Atqa, tag.Sak);
            if (searchStart == MifareKeySearchStart.Selected && selectedSector >= dump.SectorCount)
                throw new ArgumentException($"selected_sector must be from 0 to {dump.SectorCount - 1} for {dump.Type}.");

            foreach (var key in seed)
            {
                if (key.Sector >= dump.SectorCount)
                    throw new ArgumentException($"Seed sector must be from 0 to {dump.SectorCount - 1} for {dump.Type}.");
                if (!await client.Mf1AuthAsync(MifareClassic.SectorTrailerBlock(key.Sector), key.KeyType, key.Key, ct).ConfigureAwait(false))
                    throw new InvalidOperationException($"Seed key failed to authenticate sector {key.Sector} Key {key.KeyType}.");
                (key.KeyType == MfKeyType.A ? dump.KeyA : dump.KeyB)[key.Sector] = key.Key;
            }

            IReadOnlyList<byte[]> knownUidKeys = [];
            if (useKnownKeys)
            {
                if (host.GetKnownMifarePositions is { } getPositions)
                {
                    foreach (var pos in await getPositions(tag.Uid, ct).ConfigureAwait(false))
                    {
                        if (pos.Sector < 0 || pos.Sector >= dump.SectorCount) continue;
                        var slot = pos.KeyType == MfKeyType.A ? dump.KeyA : dump.KeyB;
                        if (slot[pos.Sector] is not null) continue;
                        if (await client.Mf1AuthAsync(MifareClassic.SectorTrailerBlock(pos.Sector), pos.KeyType, pos.Key, ct).ConfigureAwait(false))
                        {
                            slot[pos.Sector] = pos.Key;
                            log($"Known key matched sector {pos.Sector} key {pos.KeyType}: {Convert.ToHexString(pos.Key)}");
                        }
                    }
                }
                if (host.GetKnownMifareKeys is { } getKnownKeys)
                    knownUidKeys = await getKnownKeys(tag.Uid, ct).ConfigureAwait(false);
            }

            var combinedKeys = CombineKeys(knownUidKeys, useBuiltinKeys ? MifareClassic.DefaultKeys : [], dictKeys, explicitKeys);
            var searchOptions = new MifareKeySearchOptions(searchMethod, searchStart, searchOrder, selectedSector);
            var recovery = new MifareKeyRecovery(client, AppServices.Hardnested, keyRecovery: host.KeyRecovery);
            var recoveryUpdates = new AttackProgress(p =>
            {
                RecoveryProgress?.Invoke(p);
                if (p.Mark == KeyMark.Found && p.Key is { } foundKey)
                    log($"Found sector {p.Sector} key {(p.KeyType == MfKeyType.A ? 'A' : 'B')}: {Convert.ToHexString(foundKey)}");
            });

            var autoResult = await recovery.RecoverAutomaticallyAsync(
                dump, combinedKeys, recoveryUpdates, ct, options: searchOptions, useKnownUidKeys: false).ConfigureAwait(false);

            RecoveryProgress?.Invoke(new("Reading card blocks..."));
            dump = await client.ReadMifareClassicAsync(
                [],
                progress: new UploadReporter(p =>
                {
                    UploadProgress?.Invoke(p);
                    RecoveryProgress?.Invoke(new($"Reading dump: sector {p.Done}/{p.Total} ({p.Recovered} blocks)")
                    {
                        Tried = p.Done,
                        Total = p.Total,
                    });
                }),
                ct: ct,
                type: dump.Type,
                existing: dump,
                keySearch: searchOptions with { Session = MifareRecoverySession.For(dump, client) }).ConfigureAwait(false);

            var recoveredList = new List<KnownMifareKey>();
            var keysTable = new LuaTable();
            var keyIndex = 1;
            for (var sector = 0; sector < dump.SectorCount; sector++)
            {
                AddKey(dump.KeyA[sector], MfKeyType.A, "A");
                AddKey(dump.KeyB[sector], MfKeyType.B, "B");
                void AddKey(byte[]? key, MfKeyType kt, string label)
                {
                    if (key is null) return;
                    recoveredList.Add(new(sector, kt, key));
                    keysTable[keyIndex++] = new LuaTable
                    {
                        ["sector"] = sector,
                        ["key_type"] = label,
                        ["key"] = Convert.ToHexString(key),
                    };
                }
            }

            var blocksTable = new LuaTable();
            for (var block = 0; block < dump.BlockCount; block++)
            {
                var data = dump.GetBlock(block);
                var row = new LuaTable
                {
                    ["block"] = block,
                    ["sector"] = MifareClassic.SectorOfBlock(block),
                    ["read"] = data is { Length: 16 },
                };
                if (data is { Length: 16 }) row["hex"] = Convert.ToHexString(data);
                blocksTable[block + 1] = row;
            }

            var result = new LuaTable
            {
                ["uid"] = Convert.ToHexString(dump.Uid),
                ["atqa"] = Convert.ToHexString(dump.Atqa),
                ["sak"] = dump.Sak.ToString("X2", CultureInfo.InvariantCulture),
                ["type"] = dump.Type.ToString(),
                ["sectors"] = dump.SectorCount,
                ["block_count"] = dump.BlockCount,
                ["blocks_read"] = dump.RecoveredBlocks,
                ["keys"] = keysTable,
                ["key_count"] = recoveredList.Count,
                ["missing_keys"] = autoResult.MissingKeys,
                ["keys_complete"] = autoResult.Complete,
                ["complete"] = autoResult.Complete && dump.RecoveredBlocks == dump.BlockCount,
                ["blocks"] = blocksTable,
            };

            if (dump.RecoveredBlocks == dump.BlockCount)
                result["dump_hex"] = Convert.ToHexString(dump.ToBin());
            if (autoResult.Message is { Length: > 0 } message)
                result["message"] = message;

            if (rememberKeys && recoveredList.Count > 0)
            {
                await remember!(dump.Uid, recoveredList, ct).ConfigureAwait(false);
                result["saved_records"] = recoveredList.Count;
            }
            else if (rememberKeys)
            {
                result["saved_records"] = 0;
            }

            if (saveCard)
            {
                var card = CardFormats.FromMifareDump(dump, cardName);
                card.Ats = tag.Ats;
                if (cardFolder.Length > 0) card.Folder = cardFolder;
                await save!(card, ct).ConfigureAwait(false);
                result["card_id"] = card.Id;
                result["card_name"] = card.Name;
            }

            completed = true;
            return context.Return(result);
        }
        finally
        {
            if (switchMode)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await client.SetDeviceModeAsync(mode, cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    if (completed) throw new IOException("Could not restore the previous device mode.", ex);
                    log("Could not restore the previous device mode: " + ex.Message);
                }
            }
        }
    }

    private static IReadOnlyList<byte[]> CombineKeys(params IEnumerable<byte[]>[] sources)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        foreach (var source in sources)
        {
            foreach (var key in source)
            {
                if (key.Length == 6 && seen.Add(Convert.ToHexString(key)))
                    keys.Add(key);
            }
        }
        return keys;
    }

    private static List<string> ReadStringArray(LuaValue value, string name, int maxItems, int maxLength)
    {
        var items = new List<string>();
        if (value.Type == LuaValueType.Nil) return items;
        var table = value.Read<LuaTable>();
        var entries = table.Take(maxItems + 1).ToArray();
        if (entries.Length > maxItems || entries.Any(p => !p.Key.TryRead<double>(out var idx)
            || idx < 1 || idx > entries.Length || idx != Math.Truncate(idx)))
            throw new ArgumentException($"{name} must be a contiguous array of at most {maxItems} strings.");
        for (var i = 1; i <= entries.Length; i++)
        {
            var text = table[i].Read<string>();
            if (string.IsNullOrEmpty(text) || text.Length > maxLength)
                throw new ArgumentException($"Each entry in {name} must contain 1-{maxLength} characters.");
            items.Add(text);
        }
        return items;
    }

    private static List<byte[]> ReadHexKeys(LuaValue value)
    {
        var keys = new List<byte[]>();
        foreach (var hex in ReadStringArray(value, "keys", 4096, 12))
        {
            if (hex.Length != 12)
                throw new ArgumentException("Each key in keys must contain 12 hexadecimal digits.");
            keys.Add(Convert.FromHexString(hex));
        }
        return keys;
    }

    private static bool OptionalBool(LuaTable table, string key, bool fallback) =>
        table[key].Type == LuaValueType.Nil ? fallback : table[key].Read<bool>();

    private static string OptionalString(LuaTable table, string key, string fallback) =>
        table[key].Type == LuaValueType.Nil ? fallback : table[key].Read<string>();
}
