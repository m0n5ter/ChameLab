using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Protocol;

namespace ChameLab.Services.Sqlite;

public sealed partial class LibraryStore
{
    internal async Task ClearKnownKeysSyncStateAsync()
    {
        await WaitUntilReadyAsync().ConfigureAwait(false);
        await _writeGate.WaitAsync().ConfigureAwait(false);
        try { await _conn.ExecuteAsync("DROP TABLE IF EXISTS known_keys_sync_state;").ConfigureAwait(false); }
        finally { _writeGate.Release(); }
    }

    /// <summary>
    /// Captures the local secrets and optionally materializes merged secrets. The baseline belongs
    /// to the current sync identity and is committed with the materialized rows, so local edits
    /// made while offline can be distinguished from incoming changes after a restart.
    /// </summary>
    internal async Task SyncKnownKeysAsync(string deviceId, Func<JsonObject, JsonObject?, JsonObject?> sync,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            await _conn.ExecuteAsync(
                "CREATE TABLE IF NOT EXISTS known_keys_sync_state (device_id TEXT PRIMARY KEY, baseline_json TEXT NOT NULL);",
                ct: ct).ConfigureAwait(false);
            var rows = await _conn.QueryAsync(
                "SELECT baseline_json FROM known_keys_sync_state WHERE device_id = @id;",
                [SqliteParam.Text("@id", deviceId)], ct).ConfigureAwait(false);
            var baseline = rows.Count == 0 ? null : JsonNode.Parse(rows[0].GetString(0)) as JsonObject;
            var local = await ExportKnownCardsJsonAsync(ct).ConfigureAwait(false);
            var merged = sync(local, baseline);
            var next = merged ?? local;

            var statements = new List<SqliteStatement>();
            if (merged is not null)
            {
                var existing = KnownCardKeys.ParseEntriesForMerge(local);
                var incoming = KnownCardKeys.ParseEntriesForMerge(merged);
                foreach (var id in existing.Keys)
                    if (!incoming.ContainsKey(id)) DeleteKnownCard(statements, id);

                foreach (var (id, entry) in incoming)
                {
                    if (existing.TryGetValue(id, out var previous)
                        && previous.Tag == entry.Tag && previous.Password == entry.Password
                        && previous.Keys.SequenceEqual(entry.Keys) && previous.Positions.SequenceEqual(entry.Positions))
                        continue;
                    DeleteKnownCard(statements, id);
                    InsertKnownCard(statements, id, entry);
                }
                changed = statements.Count > 0;
            }

            if (!JsonNode.DeepEquals(baseline, next))
            {
                statements.Add(new("DELETE FROM known_keys_sync_state;"));
                statements.Add(new("INSERT INTO known_keys_sync_state (device_id, baseline_json) VALUES (@id, @json);",
                    [SqliteParam.Text("@id", deviceId), SqliteParam.Text("@json", next.ToJsonString())]));
            }
            if (statements.Count > 0)
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
        if (changed) KnownKeysChanged?.Invoke();
    }

    private static void DeleteKnownCard(List<SqliteStatement> statements, KnownCardId id) =>
        statements.Add(new("DELETE FROM known_cards WHERE family = @fam AND uid = @uid;",
            [SqliteParam.Int("@fam", (int)id.Family), SqliteParam.Blob("@uid", Convert.FromHexString(id.Uid))]));

    private static void InsertKnownCard(List<SqliteStatement> statements, KnownCardId id, KnownCardKeys.ParsedEntry entry)
    {
        var uid = Convert.FromHexString(id.Uid);
        var family = (int)id.Family;
        statements.Add(new(
            "INSERT INTO known_cards (family, uid, uid_hex, tag) VALUES (@fam, @uid, @hex, @tag);",
            [SqliteParam.Int("@fam", family), SqliteParam.Blob("@uid", uid),
                SqliteParam.Text("@hex", id.Uid), SqliteParam.Int("@tag", entry.Tag is { } tag ? (int)tag : null)]));
        if (id.Family == KnownCardFamily.MifareClassic)
        {
            for (var i = 0; i < entry.Keys.Count; i++)
                statements.Add(new("INSERT INTO known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Blob("@key", Convert.FromHexString(entry.Keys[i])),
                        SqliteParam.Int("@pos", i)]));
            foreach (var position in entry.Positions)
                statements.Add(new("INSERT INTO known_mifare_positions (family, uid, sector, key_type, key) VALUES (0, @uid, @sec, @kt, @key);",
                    [SqliteParam.Blob("@uid", uid), SqliteParam.Int("@sec", position.Sector),
                        SqliteParam.Int("@kt", position.KeyType == MfKeyType.A ? 0 : 1),
                        SqliteParam.Blob("@key", Convert.FromHexString(position.Key))]));
        }
        else if (entry.Password is { } password)
        {
            statements.Add(new("INSERT INTO known_passwords (family, uid, password) VALUES (@fam, @uid, @pwd);",
                [SqliteParam.Int("@fam", family), SqliteParam.Blob("@uid", uid),
                    SqliteParam.Blob("@pwd", Convert.FromHexString(password))]));
        }
    }
}
