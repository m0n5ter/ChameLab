using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Sync;

namespace ChameLab.Services.Sqlite;

public sealed partial class LibraryStore
{
    internal const string CardGuidMigrationDetail = "card_guid_migration";

    private async Task BackfillCardGuidsAsync(CancellationToken ct)
    {
        var rows = await _conn.QueryAsync("SELECT id FROM cards;", ct: ct).ConfigureAwait(false);
        var ids = rows.Select(r => r.GetStringOrNull(0)).ToArray();
        var usedGuids = ids.Select(id => Guid.TryParse(id, out var guid) ? guid : Guid.Empty).ToHashSet();
        var metadata = await ReadMetadataAsync(ct).ConfigureAwait(false);
        var hasSyncState = metadata.ContainsKey(LibraryDatabaseSchema.SyncMaterializedVectorKey);
        var upgrade = new List<SqliteStatement> { new("PRAGMA defer_foreign_keys = ON;") };

        foreach (var oldId in ids)
        {
            if (Guid.TryParse(oldId, out var existing) && existing != Guid.Empty) continue;

            var guid = Guid.NewGuid();
            if (hasSyncState && oldId is not null)
            {
                // Derive the same UUID on replicas upgrading the same synced card ID.
                var bytes = SyncCrypto.Sha256(Encoding.UTF8.GetBytes("ChameLab.CardGuid:" + oldId));
                bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // Version 8
                bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC variant
                guid = new Guid(bytes.AsSpan(0, 16), bigEndian: true);
            }
            while (!usedGuids.Add(guid)) guid = Guid.NewGuid();

            var newId = guid.ToString();
            var parameters = new[] { SqliteParam.Text("@old", oldId), SqliteParam.Text("@new", newId) };
            upgrade.Add(new("UPDATE cards SET id = @new WHERE id IS @old;", parameters));
            upgrade.Add(new("UPDATE card_payloads SET card_id = @new WHERE card_id IS @old;", parameters));
            if (oldId is not null)
                AppendRevisionBump(upgrade, 0, oldId, changeKind: 1, source: 0, detail: CardGuidMigrationDetail);
            AppendRevisionBump(upgrade, 0, newId, changeKind: 0, source: 0);
        }

        // The payload is also read independently of the card summary and must carry the same ID.
        upgrade.Add(new("UPDATE card_payloads SET payload_json = json_set(payload_json, '$.id', card_id) WHERE json_extract(payload_json, '$.id') IS NOT card_id;"));
        upgrade.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, '4');",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.SchemaVersionKey)]));
        await _conn.ExecuteBatchAsync(upgrade, transactional: true, ct).ConfigureAwait(false);
    }

    private static CardSummary ReadCardSummary(SqliteRow r) => new(
        Id: r.GetString(0),
        Folder: r.GetString(1),
        Position: r.GetInt32(2),
        Name: r.GetString(3),
        Color: r.GetString(4),
        Uid: r.GetBlob(5),
        UidHex: r.GetString(6),
        Tag: (TagSpecificType)r.GetInt32(7),
        SlotTag: (TagSpecificType)r.GetInt32(8),
        Sense: (TagSenseType)r.GetInt32(9),
        HasData: r.GetBoolean(10),
        ContentHash: r.GetString(11));

    private const string CardSummaryColumns =
        "id, folder_path, position, name, color, uid, uid_hex, tag, slot_tag, sense, has_data, content_hash";

    public async Task<PagedResult<CardSummary>> QueryCardsPageAsync(
        CardQuery query,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var noName = string.IsNullOrEmpty(query.UnnamedLabel) ? Strings.Common_NoName : query.UnnamedLabel;

        var parameters = new List<SqliteParam>
        {
            SqliteParam.Text("@folder", query.Folder),
            SqliteParam.Text("@noName", noName),
        };
        string scopeWhere;
        if (!query.IncludeSubfolders)
        {
            scopeWhere = "folder_path = @folder";
        }
        else if (string.IsNullOrEmpty(query.Folder))
        {
            scopeWhere = "1 = 1";
        }
        else
        {
            var folderPrefix = query.Folder + FolderPath.Separator;
            parameters.Add(SqliteParam.Text("@folderPrefix", folderPrefix));
            parameters.Add(SqliteParam.Int("@folderPrefixLen", folderPrefix.Length));
            scopeWhere = "(folder_path = @folder OR substr(folder_path, 1, @folderPrefixLen) = @folderPrefix)";
        }
        var where = new StringBuilder(scopeWhere);

        if (query.SenseFilter is { } sense)
        {
            where.Append(" AND sense = @sense");
            parameters.Add(SqliteParam.Int("@sense", (int)sense));
        }
        if (query.TagFilter is { } tagFilter)
        {
            where.Append(" AND tag = @tag");
            parameters.Add(SqliteParam.Int("@tag", (int)tagFilter));
        }

        if (!string.IsNullOrWhiteSpace(query.Filter))
        {
            var rawFilter = query.Filter;
            var nameLike = "%" + LibraryHelpers.EscapeLike(LibraryHelpers.FoldForSearch(rawFilter)) + "%";
            parameters.Add(SqliteParam.Text("@nameLike", nameLike));

            var sub = new StringBuilder("(name_fold LIKE @nameLike ESCAPE '\\'");
            if (noName.Contains(rawFilter, StringComparison.OrdinalIgnoreCase))
                sub.Append(" OR trim(name) = ''");

            var compact = rawFilter.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (compact.Length > 0 && compact.All(Uri.IsHexDigit))
            {
                parameters.Add(SqliteParam.Text("@uidLike", "%" + LibraryHelpers.EscapeLike(compact.ToUpperInvariant()) + "%"));
                sub.Append(" OR uid_hex LIKE @uidLike ESCAPE '\\'");
            }

            var matchingTags = LibraryHelpers.MatchingTagValues(rawFilter);
            if (matchingTags.Count > 0)
            {
                sub.Append(" OR tag IN (");
                for (var i = 0; i < matchingTags.Count; i++)
                {
                    if (i > 0) sub.Append(',');
                    var pName = $"@mtag{i}";
                    sub.Append(pName);
                    parameters.Add(SqliteParam.Int(pName, matchingTags[i]));
                }
                sub.Append(')');
            }
            sub.Append(')');
            where.Append(" AND ").Append(sub);
        }

        var orderBy = query.Sort switch
        {
            CardSortOrder.Name =>
                "CASE WHEN trim(name) = '' THEN @noName ELSE name END COLLATE CHAMELAB_NAT ASC, id ASC",
            CardSortOrder.NameDesc =>
                "CASE WHEN trim(name) = '' THEN @noName ELSE name END COLLATE CHAMELAB_NAT DESC, id ASC",
            CardSortOrder.Type =>
                "(tag = 0) ASC, tag ASC, CASE WHEN trim(name) = '' THEN @noName ELSE name END COLLATE CHAMELAB_NAT ASC, id ASC",
            CardSortOrder.TypeDesc =>
                "(tag = 0) ASC, tag DESC, CASE WHEN trim(name) = '' THEN @noName ELSE name END COLLATE CHAMELAB_NAT ASC, id ASC",
            CardSortOrder.AddedDesc =>
                "added_at DESC, id DESC",
            CardSortOrder.AddedAsc =>
                "added_at ASC, id ASC",
            _ => "position ASC, id ASC",
        };

        var countsRows = await _conn.QueryAsync(
            $"""
            SELECT
                (SELECT COUNT(*) FROM cards WHERE {where}),
                (SELECT COUNT(*) FROM cards WHERE {scopeWhere}),
                (SELECT COUNT(*) FROM cards);
            """, parameters, ct).ConfigureAwait(false);

        var totalMatched = countsRows[0].GetInt32(0);
        var totalInScope = countsRows[0].GetInt32(1);
        var totalLibrary = countsRows[0].GetInt32(2);

        var pageParams = new List<SqliteParam>(parameters)
        {
            SqliteParam.Int("@limit", Math.Max(0, limit)),
            SqliteParam.Int("@offset", Math.Max(0, offset)),
        };

        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards WHERE {where} ORDER BY {orderBy} LIMIT @limit OFFSET @offset;",
            pageParams, ct).ConfigureAwait(false);

        var items = rows.Select(ReadCardSummary).ToArray();
        return new PagedResult<CardSummary>(items, totalMatched, totalInScope, totalLibrary);
    }

    public async Task<CardSummary?> GetCardSummaryAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards WHERE id = @id;",
            [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
        return rows.Count == 1 ? ReadCardSummary(rows[0]) : null;
    }

    public async Task<IReadOnlyList<CardSummary>> GetAllCardSummariesAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards ORDER BY position ASC, id ASC;",
            ct: ct).ConfigureAwait(false);
        return rows.Select(ReadCardSummary).ToArray();
    }

    public async Task<IReadOnlyList<CardSummary>> GetCardSummariesBySenseAsync(TagSenseType sense, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards WHERE sense = @sense ORDER BY position ASC, id ASC;",
            [SqliteParam.Int("@sense", (int)sense)], ct).ConfigureAwait(false);
        return rows.Select(ReadCardSummary).ToArray();
    }

    public async Task<IReadOnlyList<CardSummary>> GetCardSummariesWithDataAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards WHERE has_data = 1 ORDER BY position ASC, id ASC;",
            ct: ct).ConfigureAwait(false);
        return rows.Select(ReadCardSummary).ToArray();
    }

    public async Task<IReadOnlyList<TagSpecificType>> GetCardTagOptionsAsync(TagSenseType? senseFilter, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = senseFilter is { } s
            ? await _conn.QueryAsync("SELECT DISTINCT tag FROM cards WHERE tag <> 0 AND sense = @sense ORDER BY tag;",
                [SqliteParam.Int("@sense", (int)s)], ct).ConfigureAwait(false)
            : await _conn.QueryAsync("SELECT DISTINCT tag FROM cards WHERE tag <> 0 ORDER BY tag;", ct: ct).ConfigureAwait(false);
        return rows.Select(r => (TagSpecificType)r.GetInt32(0)).ToArray();
    }

    public async Task<CardSave?> GetCardAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT payload_json FROM card_payloads WHERE card_id = @id;",
            [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
        if (rows.Count != 1) return null;
        Interlocked.Increment(ref _payloadReadsCount);
        return CardSave.FromJson(rows[0].GetString(0));
    }

    public async Task<IReadOnlyList<CardSave>> GetAllCardsAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id ORDER BY c.position ASC, c.id ASC;",
            ct: ct).ConfigureAwait(false);
        var result = new List<CardSave>(rows.Count);
        foreach (var r in rows)
        {
            Interlocked.Increment(ref _payloadReadsCount);
            result.Add(CardSave.FromJson(r.GetString(0)));
        }
        return result;
    }

    public async Task<string> FreeCardNameAsync(string? name, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync("SELECT name FROM cards;", ct: ct).ConfigureAwait(false);
        return UniqueName.Next(name, rows.Select(r => r.GetString(0)));
    }

    public async Task EnsureUniqueCardNamesAsync(IEnumerable<CardSave> cards, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync("SELECT name FROM cards;", ct: ct).ConfigureAwait(false);
        var taken = rows.Select(r => r.GetString(0).Trim()).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        foreach (var card in cards)
            card.Name = UniqueName.Next(card.Name, taken);
    }

    public async Task AddCardsAsync(IEnumerable<CardSave> cards, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var list = cards.ToList();
        if (list.Count == 0) return;
        await RememberCardKeysAsync(list, ct).ConfigureAwait(false);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingIds = (await _conn.QueryAsync("SELECT id FROM cards;", ct: ct).ConfigureAwait(false))
                .Select(r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            var (nextPos, nextAddedAt) = await NextPositionAndAddedAtAsync("cards", ct).ConfigureAwait(false);

            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var insertRows = new List<CardBulkInsertRow>(list.Count);
            var changeStatements = new List<SqliteStatement>();

            foreach (var card in list)
            {
                if (!existingIds.Add(card.Id))
                    card.Id = Guid.NewGuid().ToString();
                var normFolder = FolderPath.Normalize(card.Folder);
                var canonicalFolder = normFolder.Length == 0
                    ? string.Empty
                    : await EnsureFolderStatementsAsync(0, normFolder, folderStatements, pendingFolders, ct).ConfigureAwait(false);
                card.Folder = canonicalFolder;
            }

            if (folderStatements.Count > 0)
            {
                foreach (var path in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 2, path, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(0, ct).ConfigureAwait(false);
            foreach (var card in list)
            {
                long? fid = card.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(card.Folder), out var id) ? id : null;
                insertRows.Add(LibraryHelpers.ToCardRow(card, fid, nextPos++, nextAddedAt++));
                AppendRevisionBump(changeStatements, 0, card.Id, changeKind: 0, source: 0);
            }

            await _conn.BulkInsertCardsAsync("cards", "card_payloads", insertRows, ct).ConfigureAwait(false);
            await _conn.ExecuteBatchAsync(changeStatements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        CardsChanged?.Invoke();
    }

    public async Task<(int Added, int Refiled)> MergeCardsAsync(
        IEnumerable<CardSave> cards,
        IEnumerable<string> folders,
        string baseFolder = "",
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var added = 0;
        var refiled = 0;
        var cardList = cards.ToList();
        await RememberCardKeysAsync(cardList, ct).ConfigureAwait(false);

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var target = FolderPath.Normalize(baseFolder);
            if (target.Length > 0)
                await EnsureFolderStatementsAsync(0, target, folderStatements, pendingFolders, ct).ConfigureAwait(false);
            foreach (var f in folders)
            {
                var combined = FolderPath.Combine(target, FolderPath.Normalize(f));
                if (combined.Length > 0)
                    await EnsureFolderStatementsAsync(0, combined, folderStatements, pendingFolders, ct).ConfigureAwait(false);
            }

            var existingRows = await _conn.QueryAsync("SELECT id, folder_path, name FROM cards;", ct: ct).ConfigureAwait(false);
            var existingById = existingRows.ToDictionary(r => r.GetString(0), r => r.GetString(1), StringComparer.Ordinal);
            var taken = existingRows.Select(r => r.GetString(2).Trim()).ToHashSet(StringComparer.CurrentCultureIgnoreCase);

            var (nextPos, nextAddedAt) = await NextPositionAndAddedAtAsync("cards", ct).ConfigureAwait(false);

            var toAdd = new List<CardSave>();
            var toRefile = new List<(string Id, string Folder)>();

            foreach (var card in cardList)
            {
                var combined = FolderPath.Combine(target, FolderPath.Normalize(card.Folder));
                var folder = combined.Length == 0
                    ? string.Empty
                    : await EnsureFolderStatementsAsync(0, combined, folderStatements, pendingFolders, ct).ConfigureAwait(false);

                if (existingById.TryGetValue(card.Id, out var existingFolder))
                {
                    if (existingFolder.Length > 0 || folder.Length == 0) continue;
                    existingById[card.Id] = folder;
                    toRefile.Add((card.Id, folder));
                    refiled++;
                    continue;
                }

                card.Folder = folder;
                card.Name = UniqueName.Next(card.Name, taken);
                existingById[card.Id] = folder;
                toAdd.Add(card);
                added++;
            }

            if (folderStatements.Count > 0)
            {
                foreach (var p in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 2, p, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(0, ct).ConfigureAwait(false);
            var statements = new List<SqliteStatement>();

            foreach (var (id, folder) in toRefile)
            {
                long? fid = folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(folder), out var fVal) ? fVal : null;
                var pRows = await _conn.QueryAsync("SELECT payload_json FROM card_payloads WHERE card_id = @id;",
                    [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
                if (pRows.Count == 1)
                {
                    Interlocked.Increment(ref _payloadReadsCount);
                    var existing = CardSave.FromJson(pRows[0].GetString(0));
                    existing.Folder = folder;
                    statements.Add(new("UPDATE cards SET folder_id = @fid, folder_path = @fpath WHERE id = @id;",
                        [SqliteParam.Int("@fid", fid), SqliteParam.Text("@fpath", folder), SqliteParam.Text("@id", id)]));
                    statements.Add(new("UPDATE card_payloads SET payload_json = @json WHERE card_id = @id;",
                        [SqliteParam.Text("@id", id), SqliteParam.Text("@json", existing.ToJson().ToJsonString())]));
                    AppendRevisionBump(statements, 0, id, changeKind: 0, source: 0);
                }
            }

            if (toAdd.Count > 0)
            {
                var insertRows = new List<CardBulkInsertRow>(toAdd.Count);
                foreach (var card in toAdd)
                {
                    long? fid = card.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(card.Folder), out var fVal) ? fVal : null;
                    insertRows.Add(LibraryHelpers.ToCardRow(card, fid, nextPos++, nextAddedAt++));
                    AppendRevisionBump(statements, 0, card.Id, changeKind: 0, source: 0);
                }
                await _conn.BulkInsertCardsAsync("cards", "card_payloads", insertRows, ct).ConfigureAwait(false);
            }

            if (statements.Count > 0)
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        CardsChanged?.Invoke();
        return (added, refiled);
    }

    public async Task UpdateCardAsync(CardSave card, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var learnKeys = true;
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var normFolder = FolderPath.Normalize(card.Folder);
            var canonicalFolder = normFolder.Length == 0
                ? string.Empty
                : await EnsureFolderStatementsAsync(0, normFolder, folderStatements, pendingFolders, ct).ConfigureAwait(false);
            card.Folder = canonicalFolder;

            if (folderStatements.Count > 0)
            {
                foreach (var path in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 2, path, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var existingRows = await _conn.QueryAsync(
                "SELECT c.position, p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id WHERE c.id = @id;",
                [SqliteParam.Text("@id", card.Id)], ct).ConfigureAwait(false);
            int position;
            long addedAt;
            if (existingRows.Count == 1)
            {
                position = existingRows[0].GetInt32(0);
                addedAt = 0; // preserved by ON CONFLICT DO UPDATE
                learnKeys = CardKeysChanged(CardSave.FromJson(existingRows[0].GetString(1)), card);
            }
            else
            {
                (position, addedAt) = await NextPositionAndAddedAtAsync("cards", ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(0, ct).ConfigureAwait(false);
            long? fid = canonicalFolder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(canonicalFolder), out var fVal) ? fVal : null;
            var row = LibraryHelpers.ToCardRow(card, fid, position, addedAt);

            var statements = new List<SqliteStatement>
            {
                new(
                    """
                    INSERT INTO cards (id, folder_id, folder_path, position, name, name_fold, color, uid, uid_hex, tag, slot_tag, sense, has_data, content_hash, identity_keys_hash, added_at)
                    VALUES (@id, @fid, @fpath, @pos, @name, @nfold, @color, @uid, @uhex, @tag, @stag, @sense, @hdata, @hash, @khash, @added_at)
                    ON CONFLICT(id) DO UPDATE SET
                        folder_id = excluded.folder_id,
                        folder_path = excluded.folder_path,
                        name = excluded.name,
                        name_fold = excluded.name_fold,
                        color = excluded.color,
                        uid = excluded.uid,
                        uid_hex = excluded.uid_hex,
                        tag = excluded.tag,
                        slot_tag = excluded.slot_tag,
                        sense = excluded.sense,
                        has_data = excluded.has_data,
                        content_hash = excluded.content_hash,
                        identity_keys_hash = excluded.identity_keys_hash;
                    """,
                    [
                        SqliteParam.Text("@id", row.Id),
                        SqliteParam.Int("@fid", row.FolderId),
                        SqliteParam.Text("@fpath", row.FolderPath),
                        SqliteParam.Int("@pos", row.Position),
                        SqliteParam.Text("@name", row.Name),
                        SqliteParam.Text("@nfold", row.NameFold),
                        SqliteParam.Text("@color", row.Color),
                        SqliteParam.Blob("@uid", row.Uid),
                        SqliteParam.Text("@uhex", row.UidHex),
                        SqliteParam.Int("@tag", row.Tag),
                        SqliteParam.Int("@stag", row.SlotTag),
                        SqliteParam.Int("@sense", row.Sense),
                        SqliteParam.Int("@hdata", row.HasData),
                        SqliteParam.Text("@hash", row.ContentHash),
                        SqliteParam.Text("@khash", row.IdentityKeysHash),
                        SqliteParam.Int("@added_at", row.AddedAt),
                    ]),
                new(
                    """
                    INSERT INTO card_payloads (card_id, payload_json) VALUES (@id, @json)
                    ON CONFLICT(card_id) DO UPDATE SET payload_json = excluded.payload_json;
                    """,
                    [SqliteParam.Text("@id", row.Id), SqliteParam.Text("@json", row.PayloadJson)]),
            };
            AppendRevisionBump(statements, 0, card.Id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (learnKeys) await RememberCardKeysAsync([card], CancellationToken.None).ConfigureAwait(false);
        CardsChanged?.Invoke();
    }

    private static bool CardKeysChanged(CardSave previous, CardSave card) =>
        !CardSave.ContentEquals(previous, card)
        || !previous.Extra.UnknownKeyA.SequenceEqual(card.Extra.UnknownKeyA)
        || !previous.Extra.UnknownKeyB.SequenceEqual(card.Extra.UnknownKeyB)
        || previous.Extra.UltralightPasswordKnown != card.Extra.UltralightPasswordKnown;

    public async Task<bool> RemoveCardAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var removed = false;
        try
        {
            var rows = await _conn.QueryAsync("SELECT 1 FROM cards WHERE id = @id;", [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (rows.Count == 0) return false;
            var statements = new List<SqliteStatement>
            {
                new("DELETE FROM cards WHERE id = @id;", [SqliteParam.Text("@id", id)]),
            };
            AppendRevisionBump(statements, 0, id, changeKind: 1, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            removed = true;
        }
        finally { _writeGate.Release(); }

        if (removed) CardsChanged?.Invoke();
        return removed;
    }

    public async Task ReorderCardsAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count <= 1) return;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            changed = await ReorderItemsInternalAsync("cards", section: 0, ids, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (changed) CardsChanged?.Invoke();
    }

    public async Task<string?> MoveCardToFolderAsync(string id, string folder, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        string? resolvedPath;
        var changed = false;
        try
        {
            var currentRows = await _conn.QueryAsync("SELECT folder_path FROM cards WHERE id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (currentRows.Count == 0) return null;

            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var norm = FolderPath.Normalize(folder);
            resolvedPath = norm.Length == 0
                ? string.Empty
                : await EnsureFolderStatementsAsync(0, norm, folderStatements, pendingFolders, ct).ConfigureAwait(false);

            if (currentRows[0].GetString(0) == resolvedPath) return resolvedPath;

            if (folderStatements.Count > 0)
            {
                foreach (var p in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 2, p, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(0, ct).ConfigureAwait(false);
            long? fid = resolvedPath.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(resolvedPath), out var fVal) ? fVal : null;

            var statements = new List<SqliteStatement>
            {
                new("UPDATE cards SET folder_id = @fid, folder_path = @fpath WHERE id = @id;",
                    [SqliteParam.Int("@fid", fid), SqliteParam.Text("@fpath", resolvedPath), SqliteParam.Text("@id", id)]),
            };
            var pRows = await _conn.QueryAsync("SELECT payload_json FROM card_payloads WHERE card_id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (pRows.Count == 1)
            {
                Interlocked.Increment(ref _payloadReadsCount);
                var card = CardSave.FromJson(pRows[0].GetString(0));
                card.Folder = resolvedPath;
                statements.Add(new("UPDATE card_payloads SET payload_json = @json WHERE card_id = @id;",
                    [SqliteParam.Text("@id", id), SqliteParam.Text("@json", card.ToJson().ToJsonString())]));
            }
            AppendRevisionBump(statements, 0, id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _writeGate.Release(); }

        if (changed) CardsChanged?.Invoke();
        return resolvedPath;
    }

    public async Task<IReadOnlyList<CardSave>> FindCardMatchesAsync(CardSave card, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var hash = card.ContentHash();
        var rows = await _conn.QueryAsync(
            """
            SELECT p.payload_json
            FROM cards c
            JOIN card_payloads p ON p.card_id = c.id
            WHERE c.content_hash = @hash
            ORDER BY c.position ASC, c.id ASC;
            """,
            [SqliteParam.Text("@hash", hash)], ct).ConfigureAwait(false);

        var matches = new List<CardSave>();
        foreach (var row in rows)
        {
            Interlocked.Increment(ref _payloadReadsCount);
            var candidate = CardSave.FromJson(row.GetString(0));
            if (CardSave.ContentEquals(candidate, card))
                matches.Add(candidate);
        }
        return matches;
    }

    public async Task<CardSave?> FindCardMatchAsync(
        CardSave card,
        string? preferredNick = null,
        string? preferredId = null,
        string? preferredName = null,
        CancellationToken ct = default)
    {
        var matches = await FindCardMatchesAsync(card, ct).ConfigureAwait(false);
        if (matches.Count == 0) return null;
        if (matches.Count == 1) return matches[0];

        CardSave? first = null;
        CardSave? byName = null;
        CardSave? byNick = null;
        var hasNick = !string.IsNullOrEmpty(preferredNick);
        foreach (var candidate in matches)
        {
            first ??= candidate;
            if (preferredId is not null && candidate.Id == preferredId) return candidate;
            if (byName is null && preferredName is not null && candidate.Name == preferredName) byName = candidate;
            if (byNick is null && hasNick && ChameleonClient.SlotNickFor(candidate) == preferredNick) byNick = candidate;
        }
        return byName ?? byNick ?? first;
    }

    public async Task<SlotCardMatch> FindSlotCardMatchAsync(CardSave card, string? preferredNick = null,
        CancellationToken ct = default)
    {
        if (await FindCardMatchAsync(card, preferredNick: preferredNick, ct: ct).ConfigureAwait(false) is { } full)
            return new(full, SlotCardMatchKind.Full);
        if (card.Uid.Length == 0) return new(null, SlotCardMatchKind.Unknown);

        var rows = await _conn.QueryAsync(
            "SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id WHERE c.slot_tag = @stag AND c.uid = @uid ORDER BY c.position, c.id;",
            [SqliteParam.Int("@stag", (int)ChameleonClient.SlotTypeFor(card.Tag)), SqliteParam.Blob("@uid", card.Uid)],
            ct).ConfigureAwait(false);
        if (rows.Count == 0) return new(null, SlotCardMatchKind.Unknown);

        var normalizedSlot = HfCompactCodec.NormalizeForSlotComparison(card);
        var slotKeysHash = normalizedSlot.IdentityKeysHash();
        var hasNick = !string.IsNullOrEmpty(preferredNick);

        CardSave? fullFirst = null, fullNick = null;
        CardSave? keysFirst = null, keysNick = null;
        CardSave? idFirst = null, idNick = null;

        foreach (var row in rows)
        {
            Interlocked.Increment(ref _payloadReadsCount);
            var candidate = CardSave.FromJson(row.GetString(0));
            var kind = SlotCardMatch.CompareNormalizedSlot(candidate, normalizedSlot, slotKeysHash);
            var nickMatch = !hasNick || ChameleonClient.SlotNickFor(candidate) == preferredNick;

            switch (kind)
            {
                case SlotCardMatchKind.Full:
                    fullFirst ??= candidate;
                    if (nickMatch)
                    {
                        fullNick ??= candidate;
                        return new(fullNick, SlotCardMatchKind.Full);
                    }
                    break;
                case SlotCardMatchKind.DataChanged:
                    keysFirst ??= candidate;
                    if (nickMatch) keysNick ??= candidate;
                    break;
                default:
                    idFirst ??= candidate;
                    if (nickMatch) idNick ??= candidate;
                    break;
            }
        }

        if ((fullNick ?? fullFirst) is { } normalizedFull)
            return new(normalizedFull, SlotCardMatchKind.Full);
        if ((keysNick ?? keysFirst) is { } keysMatch)
            return new(keysMatch, SlotCardMatchKind.DataChanged);
        return new(idNick ?? idFirst, SlotCardMatchKind.DataAndKeysChanged);
    }

    public async Task<string?> FindCardNameByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT name FROM cards WHERE id = @id LIMIT 1;",
            [SqliteParam.Text("@id", id)],
            ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0].GetString(0) : null;
    }

    public async Task<string?> FindCardNameByIdentityAsync(
        TagSpecificType tag,
        byte[] uid,
        string? preferredNick = null,
        CancellationToken ct = default)
    {
        if (uid.Length == 0) return null;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT name, tag, uid FROM cards WHERE slot_tag = @stag AND uid = @uid ORDER BY position ASC, id ASC;",
            [SqliteParam.Int("@stag", (int)ChameleonClient.SlotTypeFor(tag)), SqliteParam.Blob("@uid", uid)],
            ct).ConfigureAwait(false);
        string? first = null;
        foreach (var row in rows)
        {
            var name = row.GetString(0);
            first ??= name;
            if (!string.IsNullOrEmpty(preferredNick))
            {
                var stub = new CardSave { Name = name, Tag = (TagSpecificType)row.GetInt32(1), Uid = row.GetBlob(2) };
                if (ChameleonClient.SlotNickFor(stub) == preferredNick)
                    return name;
            }
            else
            {
                return name;
            }
        }
        return first;
    }

    public async Task<CardSummary?> FindSlotFallbackMatchAsync(
        TagSenseType sense,
        TagSpecificType slotTag,
        string nick,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {CardSummaryColumns} FROM cards WHERE sense = @sense AND slot_tag = @stag ORDER BY position ASC, id ASC;",
            [SqliteParam.Int("@sense", (int)sense), SqliteParam.Int("@stag", (int)slotTag)], ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            var summary = ReadCardSummary(row);
            if (ChameleonClient.SlotNickFor(new CardSave { Name = summary.Name, Uid = summary.Uid }) == nick)
                return summary;
        }
        return null;
    }

    public async Task<CardSave?> FindScanMatchAsync(CardSave scanned, CancellationToken ct = default)
    {
        if (scanned.Uid.Length == 0) return null;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var slotTag = (int)ChameleonClient.SlotTypeFor(scanned.Tag);
        var rows = scanned.Sense == TagSenseType.Lf
            ? await _conn.QueryAsync(
                """
                SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id
                WHERE c.sense = @sense AND c.slot_tag = @stag AND c.uid = @uid
                ORDER BY c.position ASC, c.id ASC LIMIT 1;
                """,
                [SqliteParam.Int("@sense", (int)scanned.Sense), SqliteParam.Int("@stag", slotTag), SqliteParam.Blob("@uid", scanned.Uid)], ct).ConfigureAwait(false)
            : await _conn.QueryAsync(
                """
                SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id
                WHERE c.sense = @sense AND c.uid = @uid
                ORDER BY c.position ASC, c.id ASC LIMIT 1;
                """,
                [SqliteParam.Int("@sense", (int)scanned.Sense), SqliteParam.Blob("@uid", scanned.Uid)], ct).ConfigureAwait(false);

        if (rows.Count == 0) return null;
        Interlocked.Increment(ref _payloadReadsCount);
        return CardSave.FromJson(rows[0].GetString(0));
    }

    public async Task<CardSave?> FindScanMatchByMemoryAsync(
        CardSave scanned,
        Func<IReadOnlyList<byte[]>, IReadOnlyList<byte[]>, bool> sameMemory,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            """
            SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id
            WHERE c.sense = @sense AND c.has_data = 1
            ORDER BY c.position ASC, c.id ASC;
            """,
            [SqliteParam.Int("@sense", (int)scanned.Sense)], ct).ConfigureAwait(false);

        foreach (var r in rows)
        {
            Interlocked.Increment(ref _payloadReadsCount);
            var candidate = CardSave.FromJson(r.GetString(0));
            if (sameMemory(candidate.Data, scanned.Data))
                return candidate;
        }
        return null;
    }

    public async Task<CardSave?> FindBackupCardMatchAsync(
        CardSave imported,
        Func<CardSave, CardSave, bool> cardsEqual,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        // 1. Exact id
        if (await GetCardAsync(imported.Id, ct).ConfigureAwait(false) is { } byId)
            return byId;

        // 2. Exact full content (hash candidates)
        var hash = imported.ContentHash();
        var hashRows = await _conn.QueryAsync(
            "SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id WHERE c.content_hash = @hash ORDER BY c.position ASC, c.id ASC;",
            [SqliteParam.Text("@hash", hash)], ct).ConfigureAwait(false);
        foreach (var r in hashRows)
        {
            Interlocked.Increment(ref _payloadReadsCount);
            var candidate = CardSave.FromJson(r.GetString(0));
            if (cardsEqual(candidate, imported)) return candidate;
        }

        // 3. Same Tag + UID (prefer matching name)
        if (imported.Uid.Length > 0)
        {
            var uidRows = await _conn.QueryAsync(
                "SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id WHERE c.tag = @tag AND c.uid = @uid ORDER BY c.position ASC, c.id ASC;",
                [SqliteParam.Int("@tag", (int)imported.Tag), SqliteParam.Blob("@uid", imported.Uid)], ct).ConfigureAwait(false);
            CardSave? firstUidMatch = null;
            foreach (var r in uidRows)
            {
                Interlocked.Increment(ref _payloadReadsCount);
                var candidate = CardSave.FromJson(r.GetString(0));
                if (string.Equals(candidate.Name, imported.Name, StringComparison.OrdinalIgnoreCase))
                    return candidate;
                firstUidMatch ??= candidate;
            }
            if (firstUidMatch is not null) return firstUidMatch;
        }

        // 4. Same Tag + Name
        if (!string.IsNullOrWhiteSpace(imported.Name))
        {
            var nameRows = await _conn.QueryAsync(
                "SELECT p.payload_json FROM cards c JOIN card_payloads p ON p.card_id = c.id WHERE c.tag = @tag AND c.name_fold = @nfold ORDER BY c.position ASC, c.id ASC LIMIT 1;",
                [SqliteParam.Int("@tag", (int)imported.Tag), SqliteParam.Text("@nfold", LibraryHelpers.FoldForSearch(imported.Name))], ct).ConfigureAwait(false);
            if (nameRows.Count > 0)
            {
                Interlocked.Increment(ref _payloadReadsCount);
                var candidate = CardSave.FromJson(nameRows[0].GetString(0));
                if (string.Equals(candidate.Name, imported.Name, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
        }

        return null;
    }

    private async Task<Dictionary<string, long>> LoadFolderIdMapAsync(int section, CancellationToken ct)
    {
        var rows = await _conn.QueryAsync("SELECT path_fold, id FROM library_folders WHERE section = @sec;",
            [SqliteParam.Int("@sec", section)], ct).ConfigureAwait(false);
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var r in rows) map[r.GetString(0)] = r.GetInt64(1);
        return map;
    }

    private async Task<bool> ReorderItemsInternalAsync(string table, int section, IReadOnlyList<string> ids, CancellationToken ct)
    {
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Count) return false;

        var inClause = new StringBuilder();
        var parameters = new List<SqliteParam>(ids.Count);
        for (var i = 0; i < ids.Count; i++)
        {
            if (i > 0) inClause.Append(',');
            var p = $"@id{i}";
            inClause.Append(p);
            parameters.Add(SqliteParam.Text(p, ids[i]));
        }

        var rows = await _conn.QueryAsync(
            $"SELECT id, position FROM {table} WHERE id IN ({inClause}) ORDER BY position ASC, id ASC;",
            parameters, ct).ConfigureAwait(false);
        if (rows.Count != ids.Count) return false;

        var currentOrder = rows.Select(r => r.GetString(0)).ToArray();
        var slots = rows.Select(r => r.GetInt32(1)).ToArray();
        var changed = false;
        var statements = new List<SqliteStatement>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (currentOrder[i] == ids[i]) continue;
            changed = true;
            statements.Add(new($"UPDATE {table} SET position = @pos WHERE id = @id;",
                [SqliteParam.Int("@pos", slots[i]), SqliteParam.Text("@id", ids[i])]));
        }
        if (!changed) return false;

        AppendRevisionBump(statements, section, string.Empty, changeKind: 2, source: 0);
        await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        return true;
    }
}
