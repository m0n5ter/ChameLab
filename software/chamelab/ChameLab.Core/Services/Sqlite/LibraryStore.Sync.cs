using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;

namespace ChameLab.Services.Sqlite;

public sealed partial class LibraryStore
{
    public async Task<(long LibraryRev, long SyncConfirmedRev, string? SyncMaterializedVector)> GetSyncStateAsync(
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var meta = await ReadMetadataAsync(ct).ConfigureAwait(false);
        long.TryParse(meta.GetValueOrDefault(LibraryDatabaseSchema.LibraryRevisionKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var libRev);
        long.TryParse(meta.GetValueOrDefault(LibraryDatabaseSchema.SyncConfirmedRevKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var confRev);
        meta.TryGetValue(LibraryDatabaseSchema.SyncMaterializedVectorKey, out var vec);
        return (libRev, confRev, vec);
    }

    public async Task<IReadOnlyList<LibraryChangeRecord>> GetLibraryChangesSinceAsync(
        long sinceRev,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT rev, section, entity_id, change_kind, source, detail FROM library_changes WHERE rev > @rev ORDER BY rev ASC;",
            [SqliteParam.Int("@rev", sinceRev)], ct).ConfigureAwait(false);
        return rows.Select(r => new LibraryChangeRecord(
            r.GetInt64(0),
            r.GetInt32(1),
            r.GetString(2),
            r.GetInt32(3),
            r.GetInt32(4),
            r.GetStringOrNull(5))).ToArray();
    }

    public async Task<IReadOnlyList<string>> GetOrderedIdsAsync(int section, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var table = section == 0 ? "cards" : "dictionaries";
        var rows = await _conn.QueryAsync(
            $"SELECT id FROM {table} ORDER BY position ASC, id ASC;",
            ct: ct).ConfigureAwait(false);
        return rows.Select(r => r.GetString(0)).ToArray();
    }

    public async Task ConfirmSyncRevisionAsync(
        long confirmedRev,
        string? materializedVectorJson = null,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var statements = new List<SqliteStatement>
            {
                new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.SyncConfirmedRevKey), SqliteParam.Text("@v", confirmedRev.ToString(CultureInfo.InvariantCulture))]),
                new("DELETE FROM library_changes WHERE rev <= @rev;",
                    [SqliteParam.Int("@rev", confirmedRev)]),
            };
            if (materializedVectorJson is not null)
            {
                statements.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.SyncMaterializedVectorKey), SqliteParam.Text("@v", materializedVectorJson)]));
            }
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }
    }

    public async Task ReplaceCardsFromSyncAsync(
        IReadOnlyList<CardSave> items,
        IEnumerable<string> folders,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var learned = new List<CardSave>();
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        IsApplyingSync = true;
        try
        {
            var folderList = new List<string>();
            var seenFolders = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var raw in folders)
            {
                var norm = FolderPath.Normalize(raw);
                if (norm.Length == 0) continue;
                foreach (var anc in FolderPath.SelfAndAncestors(norm))
                    if (seenFolders.Add(anc)) folderList.Add(anc);
            }
            foreach (var card in items)
            {
                var norm = FolderPath.Normalize(card.Folder);
                if (norm.Length == 0) continue;
                foreach (var anc in FolderPath.SelfAndAncestors(norm))
                    if (seenFolders.Add(anc)) folderList.Add(anc);
                card.Folder = folderList.FirstOrDefault(f => FolderPath.Same(f, norm)) ?? norm;
            }

            // Read current card payloads only if needed? Compare existing id/folder/position/payload_json to avoid rewriting unchanged rows.
            var existingPayloads = (await _conn.QueryAsync(
                "SELECT c.id, c.position, p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id;",
                ct: ct).ConfigureAwait(false))
                .ToDictionary(r => r.GetString(0), r => (Pos: r.GetInt32(1), Json: r.GetString(2)), StringComparer.Ordinal);

            var statements = new List<SqliteStatement>
            {
                new("DELETE FROM library_folders WHERE section = 0;"),
            };
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in folderList)
                await EnsureFolderStatementsForSyncAsync(0, path, statements, pendingFolders).ConfigureAwait(false);

            var incomingIds = items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var oldId in existingPayloads.Keys)
            {
                if (!incomingIds.Contains(oldId))
                    statements.Add(new("DELETE FROM cards WHERE id = @id;", [SqliteParam.Text("@id", oldId)]));
            }

            if (statements.Count > 0)
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);

            var folderIds = await LoadFolderIdMapAsync(0, ct).ConfigureAwait(false);
            var (_, nextAddedAt) = await NextPositionAndAddedAtAsync("cards", ct).ConfigureAwait(false);
            var updateStatements = new List<SqliteStatement>();
            var newInserts = new List<CardBulkInsertRow>();

            for (var idx = 0; idx < items.Count; idx++)
            {
                var card = items[idx];
                var pos = idx + 1;
                long? fid = card.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(card.Folder), out var fVal) ? fVal : null;
                var isExisting = existingPayloads.TryGetValue(card.Id, out var prev);
                var row = LibraryHelpers.ToCardRow(card, fid, pos, isExisting ? 0 : nextAddedAt++);
                if (!isExisting)
                    learned.Add(card);
                else if (prev.Json != row.PayloadJson)
                {
                    var previous = CardSave.FromJson(prev.Json);
                    if (CardKeysChanged(previous, card))
                        learned.Add(card);
                }

                if (isExisting)
                {
                    if (prev.Json == row.PayloadJson && prev.Pos == pos)
                    {
                        // Folder id might have shifted if library_folders rows got recreated; keep folder_id synced.
                        updateStatements.Add(new("UPDATE cards SET folder_id = @fid WHERE id = @id;",
                            [SqliteParam.Int("@fid", fid), SqliteParam.Text("@id", card.Id)]));
                        continue;
                    }
                    updateStatements.Add(new(
                        """
                        UPDATE cards
                        SET folder_id = @fid, folder_path = @fpath, position = @pos, name = @name, name_fold = @nfold,
                            color = @color, uid = @uid, uid_hex = @uhex, tag = @tag, slot_tag = @stag, sense = @sense,
                            has_data = @hdata, content_hash = @hash, identity_keys_hash = @khash
                        WHERE id = @id;
                        """,
                        [
                            SqliteParam.Int("@fid", row.FolderId), SqliteParam.Text("@fpath", row.FolderPath),
                            SqliteParam.Int("@pos", row.Position), SqliteParam.Text("@name", row.Name),
                            SqliteParam.Text("@nfold", row.NameFold), SqliteParam.Text("@color", row.Color),
                            SqliteParam.Blob("@uid", row.Uid), SqliteParam.Text("@uhex", row.UidHex),
                            SqliteParam.Int("@tag", row.Tag), SqliteParam.Int("@stag", row.SlotTag),
                            SqliteParam.Int("@sense", row.Sense), SqliteParam.Int("@hdata", row.HasData),
                            SqliteParam.Text("@hash", row.ContentHash), SqliteParam.Text("@id", row.Id),
                            SqliteParam.Text("@khash", row.IdentityKeysHash),
                        ]));
                    updateStatements.Add(new("UPDATE card_payloads SET payload_json = @json WHERE card_id = @id;",
                        [SqliteParam.Text("@id", row.Id), SqliteParam.Text("@json", row.PayloadJson)]));
                }
                else
                {
                    newInserts.Add(row);
                }
            }

            if (newInserts.Count > 0)
                await _conn.BulkInsertCardsAsync("cards", "card_payloads", newInserts, ct).ConfigureAwait(false);
            AppendRevisionBump(updateStatements, 0, "*", changeKind: 3, source: 1);
            await _conn.ExecuteBatchAsync(updateStatements, transactional: true, ct).ConfigureAwait(false);
        }
        finally
        {
            IsApplyingSync = false;
            _writeGate.Release();
        }

        await RememberCardKeysAsync(learned, CancellationToken.None).ConfigureAwait(false);
        CardsChanged?.Invoke();
    }

    public async Task ReplaceDictionariesFromSyncAsync(
        IReadOnlyList<KeyDictionary> items,
        IEnumerable<string> folders,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        IsApplyingSync = true;
        try
        {
            var folderList = new List<string>();
            var seenFolders = new HashSet<string>(StringComparer.CurrentCultureIgnoreCase);
            foreach (var raw in folders)
            {
                var norm = FolderPath.Normalize(raw);
                if (norm.Length == 0) continue;
                foreach (var anc in FolderPath.SelfAndAncestors(norm))
                    if (seenFolders.Add(anc)) folderList.Add(anc);
            }
            foreach (var dict in items)
            {
                var norm = FolderPath.Normalize(dict.Folder);
                if (norm.Length == 0) continue;
                foreach (var anc in FolderPath.SelfAndAncestors(norm))
                    if (seenFolders.Add(anc)) folderList.Add(anc);
                dict.Folder = folderList.FirstOrDefault(f => FolderPath.Same(f, norm)) ?? norm;
            }

            var existingAddedAt = (await _conn.QueryAsync("SELECT id, added_at FROM dictionaries;", ct: ct).ConfigureAwait(false))
                .ToDictionary(r => r.GetString(0), r => r.GetInt64(1), StringComparer.Ordinal);
            var maxAddedAt = existingAddedAt.Count > 0 ? existingAddedAt.Values.Max() : 0;
            var nextAddedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), maxAddedAt + 1);

            var statements = new List<SqliteStatement>
            {
                new("DELETE FROM library_folders WHERE section = 1;"),
                new("DELETE FROM dictionaries;"),
            };
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in folderList)
                await EnsureFolderStatementsForSyncAsync(1, path, statements, pendingFolders).ConfigureAwait(false);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);

            var folderIds = await LoadFolderIdMapAsync(1, ct).ConfigureAwait(false);
            for (var i = 0; i < items.Count; i++)
            {
                var dict = items[i];
                long? fid = dict.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(dict.Folder), out var fVal) ? fVal : null;
                var addedAt = existingAddedAt.TryGetValue(dict.Id, out var prevAddedAt) ? prevAddedAt : nextAddedAt++;
                await UpsertDictionaryInternalAsync(dict, fid, i + 1, source: 1, ct, addedAt: addedAt).ConfigureAwait(false);
            }

            var rev = new List<SqliteStatement>();
            AppendRevisionBump(rev, 1, "*", changeKind: 3, source: 1);
            await _conn.ExecuteBatchAsync(rev, transactional: true, ct).ConfigureAwait(false);
        }
        finally
        {
            IsApplyingSync = false;
            _writeGate.Release();
        }

        DictionariesChanged?.Invoke();
    }

    private static Task EnsureFolderStatementsForSyncAsync(
        int section,
        string path,
        List<SqliteStatement> statements,
        Dictionary<string, string> pendingPaths)
    {
        var at = string.Empty;
        foreach (var segment in path.Split(FolderPath.Separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = FolderPath.Combine(at, segment);
            var fold = LibraryHelpers.FoldForSearch(next);
            if (pendingPaths.TryGetValue(fold, out var canonical))
            {
                at = canonical;
                continue;
            }
            var parentFold = LibraryHelpers.FoldForSearch(at);
            var nameFold = LibraryHelpers.FoldForSearch(segment);
            statements.Add(new(
                """
                INSERT INTO library_folders (section, parent_id, name, name_fold, path, path_fold)
                VALUES (
                    @sec,
                    CASE WHEN @parent_fold = '' THEN NULL
                         ELSE (SELECT id FROM library_folders WHERE section = @sec AND path_fold = @parent_fold)
                    END,
                    @name, @name_fold, @path, @path_fold
                );
                """,
                [
                    SqliteParam.Int("@sec", section),
                    SqliteParam.Text("@parent_fold", parentFold),
                    SqliteParam.Text("@name", segment),
                    SqliteParam.Text("@name_fold", nameFold),
                    SqliteParam.Text("@path", next),
                    SqliteParam.Text("@path_fold", fold),
                ]));
            pendingPaths[fold] = next;
            at = next;
        }
        return Task.CompletedTask;
    }
}
