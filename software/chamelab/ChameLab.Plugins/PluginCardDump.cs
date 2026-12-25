using ChameLab.Models;
using Lua;

namespace ChameLab.Plugins;

internal static class PluginCardDump
{
    public const int MaxDesfireApplications = 64;
    public const int MaxDesfireFiles = 256;
    public const int MaxDesfirePayloadBytes = 65536;

    public static LuaTable ToTable(CardSave card, int? pageCount = null, bool allowComplete = true)
    {
        if (card.Data.Count > 4096 || card.Data.Sum(row => (long)row.Length) > 4096)
            throw new InvalidOperationException("Plugin card dumps are limited to 4096 rows and 4096 bytes.");

        var classicBlocks = card.Tag.MifareClassicBlocks();
        var expectedCount = classicBlocks > 0 ? classicBlocks : pageCount ?? card.Tag.UltralightPages();
        var blockSize = classicBlocks > 0 ? 16 : 4;
        var blockCount = Math.Max(expectedCount, card.Data.Count);
        var complete = allowComplete && expectedCount > 0 && card.Data.Count == expectedCount;
        var blocks = new LuaTable();
        var readCount = 0;
        for (var index = 0; index < blockCount; index++)
        {
            var data = index < card.Data.Count ? card.Data[index] : [];
            var row = new LuaTable { ["block"] = index, ["read"] = data.Length > 0 };
            if (data.Length > 0)
            {
                row["hex"] = Convert.ToHexString(data);
                readCount++;
            }
            complete &= data.Length == blockSize;
            blocks[index + 1] = row;
        }

        if (card.Extra.Desfire is { } desfire)
            complete = allowComplete && !desfire.IsPartial && desfire.DirectoryStatus is DesfireReadStatus.Ok or DesfireReadStatus.Empty;

        var result = new LuaTable
        {
            ["id"] = card.Id, ["tag"] = card.Tag.ToString(), ["uid"] = Convert.ToHexString(card.Uid),
            ["name"] = card.Name, ["folder"] = card.Folder, ["color"] = card.Color,
            ["sak"] = card.Sak.ToString("X2"), ["atqa"] = Convert.ToHexString(card.Atqa),
            ["ats"] = Convert.ToHexString(card.Ats), ["blocks"] = blocks,
            ["block_count"] = blockCount, ["blocks_read"] = readCount, ["complete"] = complete,
        };
        if (complete && card.Data.Count > 0)
            result["dump_hex"] = Convert.ToHexString(card.Data.SelectMany(row => row).ToArray());
        if (card.Extra.UltralightVersion.Length > 0)
            result["version"] = Convert.ToHexString(card.Extra.UltralightVersion);
        if (card.Extra.UltralightSignature.Length > 0)
            result["signature"] = Convert.ToHexString(card.Extra.UltralightSignature);
        AddNumbers(result, "counters", card.Extra.UltralightCounters);
        AddNumbers(result, "unknown_key_a", card.Extra.UnknownKeyA);
        AddNumbers(result, "unknown_key_b", card.Extra.UnknownKeyB);
        if (card.Extra.Desfire is { } snap)
            result["desfire"] = ToDesfireTable(snap);
        return result;
    }

    private static LuaTable ToDesfireTable(DesfireSnapshot snap)
    {
        if (snap.Applications.Count > MaxDesfireApplications)
            throw new InvalidOperationException($"DESFire plugin dumps are limited to {MaxDesfireApplications} applications.");

        var totalFiles = 0;
        long totalBytes = 0;
        var apps = new LuaTable();
        for (var i = 0; i < snap.Applications.Count; i++)
        {
            var app = snap.Applications[i];
            totalFiles += app.Files.Count;
            if (totalFiles > MaxDesfireFiles)
                throw new InvalidOperationException($"DESFire plugin dumps are limited to {MaxDesfireFiles} files.");

            var files = new LuaTable();
            for (var j = 0; j < app.Files.Count; j++)
            {
                var file = app.Files[j];
                totalBytes += file.PayloadByteCount;
                if (totalBytes > MaxDesfirePayloadBytes)
                    throw new InvalidOperationException($"DESFire plugin dumps are limited to {MaxDesfirePayloadBytes} payload bytes.");

                var f = new LuaTable
                {
                    ["id"] = (int)file.FileId,
                    ["type"] = file.FileType.ToString(),
                    ["comm_mode"] = file.CommMode.ToString(),
                    ["access_rights"] = (int)file.AccessRights,
                    ["size"] = file.Size,
                    ["max_records"] = file.MaxRecords,
                    ["current_records"] = file.CurrentRecords,
                    ["status"] = file.Status.ToString(),
                };
                if (file.DesfireStatusCode.HasValue) f["desfire_status"] = (int)file.DesfireStatusCode.Value;
                if (file.Data.Length > 0) f["data"] = Convert.ToHexString(file.Data);
                if (file.Records.Count > 0)
                {
                    var recs = new LuaTable();
                    for (var r = 0; r < file.Records.Count; r++)
                        recs[r + 1] = Convert.ToHexString(file.Records[r]);
                    f["records"] = recs;
                }
                if (file.Value.HasValue) f["value"] = file.Value.Value;
                if (file.LowerLimit.HasValue) f["lower_limit"] = file.LowerLimit.Value;
                if (file.UpperLimit.HasValue) f["upper_limit"] = file.UpperLimit.Value;
                files[j + 1] = f;
            }

            var a = new LuaTable
            {
                ["aid"] = app.Aid.ToUpperInvariant(),
                ["file_list_status"] = app.FileListStatus.ToString(),
                ["files"] = files,
            };
            if (app.KeySettings.HasValue) a["key_settings"] = (int)app.KeySettings.Value;
            if (app.MaxKeys.HasValue) a["max_keys"] = (int)app.MaxKeys.Value;
            if (app.DesfireStatusCode.HasValue) a["desfire_status"] = (int)app.DesfireStatusCode.Value;
            apps[i + 1] = a;
        }

        var version = new LuaTable
        {
            ["hardware"] = Convert.ToHexString(snap.Version.Hardware),
            ["software"] = Convert.ToHexString(snap.Version.Software),
            ["manufacturing"] = Convert.ToHexString(snap.Version.Manufacturing),
            ["variant"] = snap.Version.VariantName,
            ["storage_bytes"] = snap.Version.StorageSizeBytes,
        };

        var result = new LuaTable
        {
            ["schema_version"] = snap.SchemaVersion,
            ["partial"] = snap.IsPartial,
            ["directory_status"] = snap.DirectoryStatus.ToString(),
            ["version"] = version,
            ["applications"] = apps,
        };
        if (snap.MasterKeySettings.HasValue) result["master_key_settings"] = (int)snap.MasterKeySettings.Value;
        if (snap.MasterMaxKeys.HasValue) result["master_max_keys"] = (int)snap.MasterMaxKeys.Value;
        if (snap.DirectoryStatusCode.HasValue) result["directory_status_code"] = (int)snap.DirectoryStatusCode.Value;
        return result;
    }

    private static void AddNumbers(LuaTable result, string field, List<int> values)
    {
        if (values.Count == 0) return;
        var items = new LuaTable();
        for (var i = 0; i < values.Count; i++) items[i + 1] = values[i];
        result[field] = items;
    }
}
