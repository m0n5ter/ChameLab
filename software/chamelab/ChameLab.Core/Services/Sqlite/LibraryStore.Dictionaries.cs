using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;

namespace ChameLab.Services.Sqlite;

public sealed partial class LibraryStore
{
    private static DictionarySummary ReadDictionarySummary(SqliteRow r, IReadOnlyDictionary<string, IReadOnlyList<int>> lengthsMap)
    {
        var id = r.GetString(0);
        var emptyLen = r.GetInt32(5);
        var keyCount = r.GetInt32(6);
        var keyLen = r.GetInt32(7);
        var lengths = keyCount == 0
            ? [emptyLen]
            : (lengthsMap.TryGetValue(id, out var l) ? l : [keyLen]);
        return new DictionarySummary(
            Id: id,
            Folder: r.GetString(1),
            Position: r.GetInt32(2),
            Name: r.GetString(3),
            Color: r.GetString(4),
            EmptyKeyLength: emptyLen,
            KeyCount: keyCount,
            KeyLength: keyLen,
            KeyLengths: lengths);
    }

    private const string DictSummaryColumns =
        "id, folder_path, position, name, color, empty_key_length, key_count, key_length";

    private async Task<Dictionary<string, IReadOnlyList<int>>> LoadDictionaryKeyLengthsMapAsync(
        IReadOnlyCollection<string>? dictionaryIds,
        CancellationToken ct)
    {
        var map = new Dictionary<string, IReadOnlyList<int>>(StringComparer.Ordinal);
        IReadOnlyList<SqliteRow> rows;
        if (dictionaryIds is null)
        {
            rows = await _conn.QueryAsync(
                "SELECT dictionary_id, key_length FROM dictionary_key_lengths ORDER BY dictionary_id, key_length;",
                ct: ct).ConfigureAwait(false);
        }
        else if (dictionaryIds.Count == 0)
        {
            return map;
        }
        else
        {
            var sb = new StringBuilder();
            var parameters = new List<SqliteParam>(dictionaryIds.Count);
            var idx = 0;
            foreach (var id in dictionaryIds)
            {
                if (idx > 0) sb.Append(',');
                var p = $"@did{idx++}";
                sb.Append(p);
                parameters.Add(SqliteParam.Text(p, id));
            }
            rows = await _conn.QueryAsync(
                $"SELECT dictionary_id, key_length FROM dictionary_key_lengths WHERE dictionary_id IN ({sb}) ORDER BY dictionary_id, key_length;",
                parameters, ct).ConfigureAwait(false);
        }

        var grouped = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var did = row.GetString(0);
            if (!grouped.TryGetValue(did, out var list))
                grouped[did] = list = new List<int>(2);
            list.Add(row.GetInt32(1));
        }
        foreach (var (did, list) in grouped) map[did] = list;
        return map;
    }

    public async Task<PagedResult<DictionarySummary>> QueryDictionariesPageAsync(
        DictionaryQuery query,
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
            scopeWhere = "d.folder_path = @folder";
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
            scopeWhere = "(d.folder_path = @folder OR substr(d.folder_path, 1, @folderPrefixLen) = @folderPrefix)";
        }
        var where = new StringBuilder(scopeWhere);

        if (query.KeyLengthFilter > 0)
        {
            parameters.Add(SqliteParam.Int("@klen", query.KeyLengthFilter));
            where.Append(" AND ((d.key_count = 0 AND d.empty_key_length = @klen) OR EXISTS (SELECT 1 FROM dictionary_key_lengths l WHERE l.dictionary_id = d.id AND l.key_length = @klen))");
        }

        if (!string.IsNullOrWhiteSpace(query.Filter))
        {
            var rawFilter = query.Filter;
            parameters.Add(SqliteParam.Text("@nameLike", "%" + LibraryHelpers.EscapeLike(LibraryHelpers.FoldForSearch(rawFilter)) + "%"));

            var sub = new StringBuilder("(d.name_fold LIKE @nameLike ESCAPE '\\'");
            if (noName.Contains(rawFilter, StringComparison.OrdinalIgnoreCase))
                sub.Append(" OR trim(d.name) = ''");

            var cleanHex = LibraryHelpers.CleanHexQuery(rawFilter);
            if (cleanHex is { Length: >= 2 })
            {
                var pairs = LibraryHelpers.QueryHexPairs(cleanHex);
                if (pairs.Length > 0)
                {
                    sub.Append(" OR (");
                    for (var i = 0; i < pairs.Length; i++)
                    {
                        if (i > 0) sub.Append(" AND ");
                        var pName = $"@hpair{i}";
                        parameters.Add(SqliteParam.Int(pName, pairs[i]));
                        sub.Append($"EXISTS (SELECT 1 FROM dictionary_hex_pairs p{i} WHERE p{i}.dictionary_id = d.id AND p{i}.pair = {pName})");
                    }
                    if (cleanHex.Length >= 3)
                    {
                        parameters.Add(SqliteParam.Text("@hexSub", cleanHex));
                        sub.Append(" AND EXISTS (SELECT 1 FROM dictionary_keys k WHERE k.dictionary_id = d.id AND instr(hex(k.key), @hexSub) > 0)");
                    }
                    sub.Append(')');
                }
            }
            sub.Append(')');
            where.Append(" AND ").Append(sub);
        }

        var orderBy = query.Sort switch
        {
            DictionarySortOrder.Name =>
                "CASE WHEN trim(d.name) = '' THEN @noName ELSE d.name END COLLATE CHAMELAB_NAT ASC, d.id ASC",
            DictionarySortOrder.NameDesc =>
                "CASE WHEN trim(d.name) = '' THEN @noName ELSE d.name END COLLATE CHAMELAB_NAT DESC, d.id ASC",
            DictionarySortOrder.Size =>
                "d.key_count DESC, CASE WHEN trim(d.name) = '' THEN @noName ELSE d.name END COLLATE CHAMELAB_NAT ASC, d.id ASC",
            DictionarySortOrder.SizeAsc =>
                "d.key_count ASC, CASE WHEN trim(d.name) = '' THEN @noName ELSE d.name END COLLATE CHAMELAB_NAT ASC, d.id ASC",
            DictionarySortOrder.AddedDesc =>
                "d.added_at DESC, d.id DESC",
            DictionarySortOrder.AddedAsc =>
                "d.added_at ASC, d.id ASC",
            _ => "d.position ASC, d.id ASC",
        };

        var countsRows = await _conn.QueryAsync(
            $"""
            SELECT
                (SELECT COUNT(*) FROM dictionaries d WHERE {where}),
                (SELECT COUNT(*) FROM dictionaries d WHERE {scopeWhere}),
                (SELECT COUNT(*) FROM dictionaries);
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
            $"SELECT {DictSummaryColumns} FROM dictionaries d WHERE {where} ORDER BY {orderBy} LIMIT @limit OFFSET @offset;",
            pageParams, ct).ConfigureAwait(false);

        var ids = rows.Select(r => r.GetString(0)).ToArray();
        var lenMap = await LoadDictionaryKeyLengthsMapAsync(ids, ct).ConfigureAwait(false);
        var items = rows.Select(r => ReadDictionarySummary(r, lenMap)).ToArray();
        return new PagedResult<DictionarySummary>(items, totalMatched, totalInScope, totalLibrary);
    }

    public async Task<DictionarySummary?> GetDictionarySummaryAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {DictSummaryColumns} FROM dictionaries WHERE id = @id;",
            [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
        if (rows.Count != 1) return null;
        var lenMap = await LoadDictionaryKeyLengthsMapAsync([id], ct).ConfigureAwait(false);
        return ReadDictionarySummary(rows[0], lenMap);
    }

    public async Task<IReadOnlyList<DictionarySummary>> GetAllDictionarySummariesAsync(
        int? requiredKeyLength = null,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = requiredKeyLength is { } len
            ? await _conn.QueryAsync(
                $"""
                SELECT {DictSummaryColumns} FROM dictionaries d
                WHERE (d.key_count = 0 AND d.empty_key_length = @len)
                   OR EXISTS (SELECT 1 FROM dictionary_key_lengths l WHERE l.dictionary_id = d.id AND l.key_length = @len)
                ORDER BY d.position ASC, d.id ASC;
                """,
                [SqliteParam.Int("@len", len)], ct).ConfigureAwait(false)
            : await _conn.QueryAsync(
                $"SELECT {DictSummaryColumns} FROM dictionaries ORDER BY position ASC, id ASC;",
                ct: ct).ConfigureAwait(false);

        var ids = rows.Select(r => r.GetString(0)).ToArray();
        var lenMap = await LoadDictionaryKeyLengthsMapAsync(ids, ct).ConfigureAwait(false);
        return rows.Select(r => ReadDictionarySummary(r, lenMap)).ToArray();
    }

    public async Task<IReadOnlyList<byte[]>> GetDictionaryKeysPageAsync(
        string id,
        int offset,
        int limit,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT key FROM dictionary_keys WHERE dictionary_id = @id ORDER BY position ASC LIMIT @limit OFFSET @offset;",
            [
                SqliteParam.Text("@id", id),
                SqliteParam.Int("@limit", Math.Max(0, limit)),
                SqliteParam.Int("@offset", Math.Max(0, offset)),
            ], ct).ConfigureAwait(false);
        Interlocked.Add(ref _materializedKeysCount, rows.Count);
        return rows.Select(r => r.GetBlob(0)).ToArray();
    }

    public async Task<IReadOnlyList<byte[]>> GetDictionaryKeysOfLengthAsync(
        string id,
        int keyLength,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT key FROM dictionary_keys WHERE dictionary_id = @id AND key_length = @len ORDER BY position ASC;",
            [SqliteParam.Text("@id", id), SqliteParam.Int("@len", keyLength)], ct).ConfigureAwait(false);
        Interlocked.Add(ref _materializedKeysCount, rows.Count);
        return rows.Select(r => r.GetBlob(0)).ToArray();
    }

    public async Task<IReadOnlyList<byte[]>> GetKeysFromDictionariesAsync(
        IReadOnlyList<string> dictionaryIds,
        int keyLength,
        CancellationToken ct = default)
    {
        if (dictionaryIds.Count == 0) return [];
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        foreach (var id in dictionaryIds)
        {
            var rows = await _conn.QueryAsync(
                "SELECT key FROM dictionary_keys WHERE dictionary_id = @id AND key_length = @len ORDER BY position ASC;",
                [SqliteParam.Text("@id", id), SqliteParam.Int("@len", keyLength)], ct).ConfigureAwait(false);
            Interlocked.Add(ref _materializedKeysCount, rows.Count);
            foreach (var r in rows)
            {
                var k = r.GetBlob(0);
                if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
            }
        }
        return keys;
    }

    /// <summary>
    /// Counts unique keys of <paramref name="keyLength"/> across the selected SQLite dictionaries and
    /// <paramref name="extraKeys"/> (e.g., built-in + UID known + trailer keys) inside SQLite without
    /// materializing <c>dictionary_keys</c> rows into managed memory.
    /// </summary>
    public async Task<int> CountUniqueKeysAsync(
        IReadOnlyList<string> dictionaryIds,
        int keyLength,
        IReadOnlyList<byte[]> extraKeys,
        CancellationToken ct = default)
    {
        var extraDistinct = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var k in extraKeys)
            if (k.Length == keyLength)
                extraDistinct.TryAdd(Convert.ToHexString(k), k);

        if (dictionaryIds.Count == 0)
            return extraDistinct.Count;

        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        var dictParams = new List<SqliteParam>(dictionaryIds.Count + 1)
        {
            SqliteParam.Int("@len", keyLength),
        };
        var dictIn = new string[dictionaryIds.Count];
        for (var i = 0; i < dictionaryIds.Count; i++)
        {
            var pName = $"@d{i}";
            dictIn[i] = pName;
            dictParams.Add(SqliteParam.Text(pName, dictionaryIds[i]));
        }
        var dictInClause = string.Join(", ", dictIn);

        var countRows = await _conn.QueryAsync(
            $"SELECT COUNT(DISTINCT key) FROM dictionary_keys WHERE dictionary_id IN ({dictInClause}) AND key_length = @len;",
            dictParams, ct).ConfigureAwait(false);
        var dictCount = countRows[0].GetInt32(0);

        var overlap = 0;
        if (extraDistinct.Count > 0)
        {
            var extraList = extraDistinct.Values.ToArray();
            const int batchSize = 250;
            for (var start = 0; start < extraList.Length; start += batchSize)
            {
                var sliceCount = Math.Min(batchSize, extraList.Length - start);
                var p = new List<SqliteParam>(dictParams.Count + sliceCount);
                p.AddRange(dictParams);
                var kIn = new string[sliceCount];
                for (var j = 0; j < sliceCount; j++)
                {
                    var kp = $"@k{j}";
                    kIn[j] = kp;
                    p.Add(SqliteParam.Blob(kp, extraList[start + j]));
                }
                var overlapRows = await _conn.QueryAsync(
                    $"SELECT COUNT(DISTINCT key) FROM dictionary_keys WHERE dictionary_id IN ({dictInClause}) AND key_length = @len AND key IN ({string.Join(", ", kIn)});",
                    p, ct).ConfigureAwait(false);
                overlap += overlapRows[0].GetInt32(0);
            }
        }

        return extraDistinct.Count + dictCount - overlap;
    }

    public async Task<IReadOnlyList<byte[]>> GetAllKeysAsync(KeyDictionaryType type, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var len = type == KeyDictionaryType.T55xx ? 4 : 6;
        var rows = await _conn.QueryAsync(
            """
            SELECT k.key
            FROM dictionary_keys k
            JOIN dictionaries d ON d.id = k.dictionary_id
            WHERE k.key_length = @len
            ORDER BY d.position ASC, d.id ASC, k.position ASC;
            """,
            [SqliteParam.Int("@len", len)], ct).ConfigureAwait(false);
        Interlocked.Add(ref _materializedKeysCount, rows.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<byte[]>();
        foreach (var r in rows)
        {
            var k = r.GetBlob(0);
            if (seen.Add(Convert.ToHexString(k))) keys.Add(k);
        }
        return keys;
    }

    public async Task<KeyDictionary?> GetDictionaryAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            $"SELECT {DictSummaryColumns} FROM dictionaries WHERE id = @id;",
            [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
        if (rows.Count != 1) return null;

        var r = rows[0];
        var keyRows = await _conn.QueryAsync(
            "SELECT key FROM dictionary_keys WHERE dictionary_id = @id ORDER BY position ASC;",
            [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
        Interlocked.Add(ref _materializedKeysCount, keyRows.Count);

        return new KeyDictionary
        {
            Id = r.GetString(0),
            Folder = r.GetString(1),
            Name = r.GetString(3),
            Color = r.GetString(4),
            KeyLength = r.GetInt32(5),
            Keys = keyRows.Select(kr => kr.GetBlob(0)).ToList(),
        };
    }

    public async Task<IReadOnlyList<KeyDictionary>> GetAllDictionariesAsync(CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var summaries = await GetAllDictionarySummariesAsync(null, ct).ConfigureAwait(false);
        var result = new List<KeyDictionary>(summaries.Count);
        foreach (var s in summaries)
        {
            var full = await GetDictionaryAsync(s.Id, ct).ConfigureAwait(false);
            if (full is not null) result.Add(full);
        }
        return result;
    }

    public async Task<string> FreeDictionaryNameAsync(string? name, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync("SELECT name FROM dictionaries;", ct: ct).ConfigureAwait(false);
        return UniqueName.Next(name, rows.Select(r => r.GetString(0)));
    }

    public async Task EnsureUniqueDictionaryNamesAsync(IEnumerable<KeyDictionary> dicts, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync("SELECT name FROM dictionaries;", ct: ct).ConfigureAwait(false);
        var taken = rows.Select(r => r.GetString(0).Trim()).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        foreach (var dict in dicts)
            dict.Name = UniqueName.Next(dict.Name, taken);
    }

    public async Task AddDictionariesAsync(IEnumerable<KeyDictionary> dicts, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var list = dicts.ToList();
        if (list.Count == 0) return;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var existingIds = (await _conn.QueryAsync("SELECT id FROM dictionaries;", ct: ct).ConfigureAwait(false))
                .Select(r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
            var (nextPos, nextAddedAt) = await NextPositionAndAddedAtAsync("dictionaries", ct).ConfigureAwait(false);

            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var dict in list)
            {
                if (!existingIds.Add(dict.Id)) dict.Id = Guid.NewGuid().ToString();
                var norm = FolderPath.Normalize(dict.Folder);
                dict.Folder = norm.Length == 0
                    ? string.Empty
                    : await EnsureFolderStatementsAsync(1, norm, folderStatements, pendingFolders, ct).ConfigureAwait(false);
            }

            if (folderStatements.Count > 0)
            {
                foreach (var p in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 3, p, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(1, ct).ConfigureAwait(false);
            foreach (var dict in list)
            {
                long? fid = dict.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(dict.Folder), out var fVal) ? fVal : null;
                await UpsertDictionaryInternalAsync(dict, fid, nextPos++, source: 0, ct, addedAt: nextAddedAt++).ConfigureAwait(false);
            }
        }
        finally { _writeGate.Release(); }

        DictionariesChanged?.Invoke();
    }

    public async Task UpdateDictionaryAsync(KeyDictionary dict, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var norm = FolderPath.Normalize(dict.Folder);
            dict.Folder = norm.Length == 0
                ? string.Empty
                : await EnsureFolderStatementsAsync(1, norm, folderStatements, pendingFolders, ct).ConfigureAwait(false);

            if (folderStatements.Count > 0)
            {
                foreach (var p in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 3, p, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var posRows = await _conn.QueryAsync("SELECT position FROM dictionaries WHERE id = @id;",
                [SqliteParam.Text("@id", dict.Id)], ct).ConfigureAwait(false);
            int pos;
            long addedAt;
            if (posRows.Count == 1)
            {
                pos = posRows[0].GetInt32(0);
                addedAt = 0; // preserved by ON CONFLICT DO UPDATE
            }
            else
            {
                (pos, addedAt) = await NextPositionAndAddedAtAsync("dictionaries", ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(1, ct).ConfigureAwait(false);
            long? fid = dict.Folder.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(dict.Folder), out var fVal) ? fVal : null;
            await UpsertDictionaryInternalAsync(dict, fid, pos, source: 0, ct, addedAt: addedAt).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        DictionariesChanged?.Invoke();
    }

    /// <summary>
    /// Commits paged edits for a large dictionary: applies edited page slices on top of untouched
    /// keys in SQLite, removes empty/duplicate rows, recomputes key counts, length stats, and hex pairs.
    /// </summary>
    public async Task UpdateDictionaryPagedAsync(
        string id,
        string name,
        string color,
        int emptyKeyLength,
        int pageSize,
        IReadOnlyDictionary<int, IReadOnlyList<byte[]>> modifiedPages,
        int? truncatedEndCount,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var headerRows = await _conn.QueryAsync(
                "SELECT folder_id, folder_path, position FROM dictionaries WHERE id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (headerRows.Count == 0)
                throw new InvalidOperationException("Dictionary no longer exists.");

            var seen = new HashSet<string>(StringComparer.Ordinal);
            var finalKeys = new List<byte[]>();

            // Read existing keys in chunks so we only hold what's needed and apply page patches in order.
            var existingCount = (await _conn.QueryAsync(
                "SELECT COUNT(*) FROM dictionary_keys WHERE dictionary_id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false))[0].GetInt32(0);

            var maxPageIndex = modifiedPages.Count > 0 ? modifiedPages.Keys.Max() : -1;
            var totalPages = Math.Max((existingCount + pageSize - 1) / pageSize, maxPageIndex + 1);
            if (truncatedEndCount is { } cap)
                totalPages = Math.Min(totalPages, (cap + pageSize - 1) / pageSize);

            for (var p = 0; p < totalPages; p++)
            {
                IEnumerable<byte[]> pageRows;
                if (modifiedPages.TryGetValue(p, out var edited))
                {
                    pageRows = edited;
                }
                else
                {
                    var offset = p * pageSize;
                    var take = truncatedEndCount is { } tCap ? Math.Max(0, Math.Min(pageSize, tCap - offset)) : pageSize;
                    if (take <= 0) break;
                    var dbRows = await _conn.QueryAsync(
                        "SELECT key FROM dictionary_keys WHERE dictionary_id = @id ORDER BY position ASC LIMIT @limit OFFSET @offset;",
                        [SqliteParam.Text("@id", id), SqliteParam.Int("@limit", take), SqliteParam.Int("@offset", offset)], ct).ConfigureAwait(false);
                    pageRows = dbRows.Select(r => r.GetBlob(0));
                }

                foreach (var k in pageRows)
                {
                    if (k.Length == 0) continue;
                    if (k.Length is < KeyDictionary.MinKeyLength or > KeyDictionary.MaxKeyLength)
                        throw new FormatException(Strings.Dictionaries_InvalidKeyLength);
                    if (seen.Add(Convert.ToHexString(k)))
                        finalKeys.Add((byte[])k.Clone());
                }
            }

            var updated = new KeyDictionary
            {
                Id = id,
                Folder = headerRows[0].GetString(1),
                Name = name.Trim(),
                Color = CardSave.NormalizeColor(color),
                KeyLength = emptyKeyLength,
                Keys = finalKeys,
            };
            await UpsertDictionaryInternalAsync(updated, headerRows[0].GetNullableInt64(0), headerRows[0].GetInt32(2), source: 0, ct)
                .ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        DictionariesChanged?.Invoke();
    }

    public async Task<int> AppendKeysToDictionaryAsync(string id, IReadOnlyList<byte[]> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0) return 0;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var addedCount = 0;
        try
        {
            var existingHeader = await _conn.QueryAsync(
                "SELECT empty_key_length, key_count, key_length FROM dictionaries WHERE id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (existingHeader.Count == 0) return 0;

            var existingRows = await _conn.QueryAsync(
                "SELECT key FROM dictionary_keys WHERE dictionary_id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            var have = existingRows.Select(r => Convert.ToHexString(r.GetBlob(0))).ToHashSet(StringComparer.Ordinal);

            var toAdd = new List<byte[]>();
            foreach (var k in keys)
            {
                if (k.Length is < KeyDictionary.MinKeyLength or > KeyDictionary.MaxKeyLength) continue;
                if (have.Add(Convert.ToHexString(k))) toAdd.Add((byte[])k.Clone());
            }
            if (toAdd.Count == 0) return 0;
            addedCount = toAdd.Count;

            var maxPosRows = await _conn.QueryAsync(
                "SELECT COALESCE(MAX(position), -1) FROM dictionary_keys WHERE dictionary_id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            var startPos = maxPosRows[0].GetInt32(0) + 1;

            const int batchSize = 2000;
            for (var i = 0; i < toAdd.Count; i += batchSize)
            {
                var slice = toAdd.Skip(i).Take(batchSize).ToArray();
                await _conn.BulkInsertDictionaryKeysAsync("dictionary_keys", id, startPos + i, slice, ct).ConfigureAwait(false);
            }

            // Recompute length counts & predominant length & insert new hex pairs.
            var lenRows = await _conn.QueryAsync(
                "SELECT key_length, COUNT(*), MIN(position) FROM dictionary_keys WHERE dictionary_id = @id GROUP BY key_length;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            var lenStats = new Dictionary<int, (int Count, int FirstPos)>();
            var total = 0;
            foreach (var lr in lenRows)
            {
                var len = lr.GetInt32(0);
                var cnt = lr.GetInt32(1);
                var minPos = lr.GetInt32(2);
                lenStats[len] = (cnt, minPos);
                total += cnt;
            }
            var predominant = LibraryHelpers.PredominantKeyLength(lenStats, existingHeader[0].GetInt32(0));

            var statements = new List<SqliteStatement>
            {
                new("DELETE FROM dictionary_key_lengths WHERE dictionary_id = @id;", [SqliteParam.Text("@id", id)]),
                new("UPDATE dictionaries SET key_count = @cnt, key_length = @klen WHERE id = @id;",
                    [SqliteParam.Text("@id", id), SqliteParam.Int("@cnt", total), SqliteParam.Int("@klen", predominant)]),
            };
            foreach (var (len, (cnt, _)) in lenStats)
            {
                statements.Add(new("INSERT INTO dictionary_key_lengths (dictionary_id, key_length, count) VALUES (@id, @len, @cnt);",
                    [SqliteParam.Text("@id", id), SqliteParam.Int("@len", len), SqliteParam.Int("@cnt", cnt)]));
            }

            var mask = new ulong[4];
            LibraryHelpers.AccumulateHexPairs(mask, toAdd);
            foreach (var pair in LibraryHelpers.MaskToPairs(mask))
            {
                statements.Add(new("INSERT OR IGNORE INTO dictionary_hex_pairs (pair, dictionary_id) VALUES (@pair, @id);",
                    [SqliteParam.Int("@pair", pair), SqliteParam.Text("@id", id)]));
            }
            AppendRevisionBump(statements, 1, id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (addedCount > 0) DictionariesChanged?.Invoke();
        return addedCount;
    }

    /// <summary>Apply a key edit and update all dictionary indexes in a single transaction.</summary>
    public async Task<int> EditDictionaryKeysAsync(string id, IReadOnlyList<byte[]> keys, DictionaryKeyEdit edit, CancellationToken ct = default)
    {
        if (keys.Any(k => k.Length is < KeyDictionary.MinKeyLength or > KeyDictionary.MaxKeyLength))
            throw new FormatException(Strings.Dictionaries_InvalidKeyLength);
        var unique = keys.DistinctBy(Convert.ToHexString).ToArray();
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        int count;
        try
        {
            var idParam = SqliteParam.Text("@id", id);
            var header = await _conn.QueryAsync("SELECT empty_key_length FROM dictionaries WHERE id = @id;", [idParam], ct).ConfigureAwait(false);
            if (header.Count == 0) throw new InvalidOperationException("Dictionary no longer exists.");

            var rows = edit == DictionaryKeyEdit.Replace ? [] : await _conn.QueryAsync(
                "SELECT position, key FROM dictionary_keys WHERE dictionary_id = @id ORDER BY position;",
                [idParam], ct).ConfigureAwait(false);
            var existing = rows.Select(r => r.GetBlob(1)).ToList();
            var statements = new List<SqliteStatement>();
            var finalKeys = existing;
            var nextPosition = rows.Count == 0 ? 0 : rows[^1].GetInt32(0) + 1;
            switch (edit)
            {
                case DictionaryKeyEdit.Add:
                    var have = existing.Select(Convert.ToHexString).ToHashSet(StringComparer.Ordinal);
                    var added = unique.Where(k => have.Add(Convert.ToHexString(k))).ToArray();
                    foreach (var key in added)
                        AppendKeyInsert(key);
                    finalKeys.AddRange(added);
                    count = added.Length;
                    break;
                case DictionaryKeyEdit.Remove:
                    var remove = unique.Select(Convert.ToHexString).ToHashSet(StringComparer.Ordinal);
                    for (var i = 0; i < existing.Count; i++)
                    {
                        if (remove.Contains(Convert.ToHexString(existing[i])))
                            statements.Add(new("DELETE FROM dictionary_keys WHERE dictionary_id = @id AND position = @pos;",
                                [idParam, SqliteParam.Int("@pos", rows[i].GetInt32(0))]));
                    }
                    count = finalKeys.RemoveAll(k => remove.Contains(Convert.ToHexString(k)));
                    break;
                case DictionaryKeyEdit.Replace:
                    statements.Add(new("DELETE FROM dictionary_keys WHERE dictionary_id = @id;", [idParam]));
                    nextPosition = 0;
                    foreach (var key in unique)
                        AppendKeyInsert(key);
                    finalKeys = unique.ToList();
                    count = finalKeys.Count;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(edit));
            }
            if (count == 0 && edit != DictionaryKeyEdit.Replace) return 0;

            void AppendKeyInsert(byte[] key) => statements.Add(new(
                "INSERT INTO dictionary_keys (dictionary_id, position, key, key_length) VALUES (@id, @pos, @key, @len);",
                [idParam, SqliteParam.Int("@pos", nextPosition++), SqliteParam.Blob("@key", key), SqliteParam.Int("@len", key.Length)]));

            var lengths = finalKeys.GroupBy(k => k.Length).ToArray();
            var predominant = lengths.OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? header[0].GetInt32(0);
            statements.Add(new("UPDATE dictionaries SET key_count = @count, key_length = @len WHERE id = @id;",
                [idParam, SqliteParam.Int("@count", finalKeys.Count), SqliteParam.Int("@len", predominant)]));
            statements.Add(new("DELETE FROM dictionary_key_lengths WHERE dictionary_id = @id;", [idParam]));
            foreach (var group in lengths)
                statements.Add(new("INSERT INTO dictionary_key_lengths (dictionary_id, key_length, count) VALUES (@id, @len, @count);",
                    [idParam, SqliteParam.Int("@len", group.Key), SqliteParam.Int("@count", group.Count())]));

            var mask = new ulong[4];
            LibraryHelpers.AccumulateHexPairs(mask, finalKeys);
            statements.Add(new("DELETE FROM dictionary_hex_pairs WHERE dictionary_id = @id;", [idParam]));
            foreach (var pair in LibraryHelpers.MaskToPairs(mask))
                statements.Add(new("INSERT INTO dictionary_hex_pairs (pair, dictionary_id) VALUES (@pair, @id);",
                    [idParam, SqliteParam.Int("@pair", pair)]));
            AppendRevisionBump(statements, 1, id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        DictionariesChanged?.Invoke();
        return count;
    }

    public async Task<bool> RenameDictionaryAsync(string id, string name, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var idParam = SqliteParam.Text("@id", id);
            var rows = await _conn.QueryAsync("SELECT name FROM dictionaries WHERE id = @id;", [idParam], ct).ConfigureAwait(false);
            if (rows.Count == 0) return false;
            if (rows[0].GetString(0) == name) return true;
            var statements = new List<SqliteStatement>
            {
                new("UPDATE dictionaries SET name = @name, name_fold = @fold WHERE id = @id;",
                    [idParam, SqliteParam.Text("@name", name), SqliteParam.Text("@fold", LibraryHelpers.FoldForSearch(name))]),
            };
            AppendRevisionBump(statements, 1, id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        DictionariesChanged?.Invoke();
        return true;
    }

    public async Task<bool> RemoveDictionaryAsync(string id, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var removed = false;
        try
        {
            var rows = await _conn.QueryAsync("SELECT 1 FROM dictionaries WHERE id = @id;", [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (rows.Count == 0) return false;
            var statements = new List<SqliteStatement>
            {
                new("DELETE FROM dictionaries WHERE id = @id;", [SqliteParam.Text("@id", id)]),
            };
            AppendRevisionBump(statements, 1, id, changeKind: 1, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            removed = true;
        }
        finally { _writeGate.Release(); }

        if (removed) DictionariesChanged?.Invoke();
        return removed;
    }

    public async Task ReorderDictionariesAsync(IReadOnlyList<string> ids, CancellationToken ct = default)
    {
        if (ids.Count <= 1) return;
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            changed = await ReorderItemsInternalAsync("dictionaries", section: 1, ids, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (changed) DictionariesChanged?.Invoke();
    }

    public async Task<string?> MoveDictionaryToFolderAsync(string id, string folder, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        string? resolvedPath;
        var changed = false;
        try
        {
            var currentRows = await _conn.QueryAsync("SELECT folder_path FROM dictionaries WHERE id = @id;",
                [SqliteParam.Text("@id", id)], ct).ConfigureAwait(false);
            if (currentRows.Count == 0) return null;

            var folderStatements = new List<SqliteStatement>();
            var pendingFolders = new Dictionary<string, string>(StringComparer.Ordinal);
            var norm = FolderPath.Normalize(folder);
            resolvedPath = norm.Length == 0
                ? string.Empty
                : await EnsureFolderStatementsAsync(1, norm, folderStatements, pendingFolders, ct).ConfigureAwait(false);

            if (currentRows[0].GetString(0) == resolvedPath) return resolvedPath;

            if (folderStatements.Count > 0)
            {
                foreach (var p in pendingFolders.Values)
                    AppendRevisionBump(folderStatements, 3, p, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(folderStatements, transactional: true, ct).ConfigureAwait(false);
            }

            var folderIds = await LoadFolderIdMapAsync(1, ct).ConfigureAwait(false);
            long? fid = resolvedPath.Length > 0 && folderIds.TryGetValue(LibraryHelpers.FoldForSearch(resolvedPath), out var fVal) ? fVal : null;
            var statements = new List<SqliteStatement>
            {
                new("UPDATE dictionaries SET folder_id = @fid, folder_path = @fpath WHERE id = @id;",
                    [SqliteParam.Int("@fid", fid), SqliteParam.Text("@fpath", resolvedPath), SqliteParam.Text("@id", id)]),
            };
            AppendRevisionBump(statements, 1, id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            changed = true;
        }
        finally { _writeGate.Release(); }

        if (changed) DictionariesChanged?.Invoke();
        return resolvedPath;
    }

    public async Task<KeyDictionary?> FindBackupDictionaryMatchAsync(
        KeyDictionary imported,
        Func<KeyDictionary, KeyDictionary, bool> dictsEqual,
        CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);

        if (await GetDictionaryAsync(imported.Id, ct).ConfigureAwait(false) is { } byId)
            return byId;

        var sameLenRows = await _conn.QueryAsync(
            "SELECT id FROM dictionaries WHERE key_count = @cnt AND key_length = @len ORDER BY position ASC, id ASC;",
            [SqliteParam.Int("@cnt", imported.Count), SqliteParam.Int("@len", imported.KeyLength)], ct).ConfigureAwait(false);
        foreach (var r in sameLenRows)
        {
            if (await GetDictionaryAsync(r.GetString(0), ct).ConfigureAwait(false) is { } candidate && dictsEqual(candidate, imported))
                return candidate;
        }

        if (!string.IsNullOrWhiteSpace(imported.Name))
        {
            var byNameRows = await _conn.QueryAsync(
                "SELECT id FROM dictionaries WHERE name_fold = @nfold ORDER BY position ASC, id ASC;",
                [SqliteParam.Text("@nfold", LibraryHelpers.FoldForSearch(imported.Name))], ct).ConfigureAwait(false);
            foreach (var r in byNameRows)
            {
                if (await GetDictionaryAsync(r.GetString(0), ct).ConfigureAwait(false) is { } candidate
                    && string.Equals(candidate.Name, imported.Name, StringComparison.OrdinalIgnoreCase))
                    return candidate;
            }
        }

        return null;
    }

    private async Task UpsertDictionaryInternalAsync(KeyDictionary dict, long? folderId, int position, int source, CancellationToken ct, long addedAt = 0)
    {
        var emptyLen = dict.EmptyKeyLength;
        var lengthStats = new Dictionary<int, (int Count, int FirstPos)>();
        var mask = new ulong[4];
        for (var i = 0; i < dict.Keys.Count; i++)
        {
            var k = dict.Keys[i];
            if (k.Length is < KeyDictionary.MinKeyLength or > KeyDictionary.MaxKeyLength)
                throw new FormatException(Strings.Dictionaries_InvalidKeyLength);
            if (lengthStats.TryGetValue(k.Length, out var s))
                lengthStats[k.Length] = (s.Count + 1, s.FirstPos);
            else
                lengthStats[k.Length] = (1, i);
            LibraryHelpers.AccumulateHexPairs(mask, k);
        }
        var predominant = LibraryHelpers.PredominantKeyLength(lengthStats, emptyLen);
        var color = CardSave.NormalizeColor(dict.Color);

        var headerStatements = new List<SqliteStatement>
        {
            new("DELETE FROM dictionary_keys WHERE dictionary_id = @id;", [SqliteParam.Text("@id", dict.Id)]),
            new("DELETE FROM dictionary_key_lengths WHERE dictionary_id = @id;", [SqliteParam.Text("@id", dict.Id)]),
            new("DELETE FROM dictionary_hex_pairs WHERE dictionary_id = @id;", [SqliteParam.Text("@id", dict.Id)]),
            new(
                """
                INSERT INTO dictionaries (id, folder_id, folder_path, position, name, name_fold, color, empty_key_length, key_count, key_length, added_at)
                VALUES (@id, @fid, @fpath, @pos, @name, @nfold, @color, @elen, @kcnt, @klen, @added_at)
                ON CONFLICT(id) DO UPDATE SET
                    folder_id = excluded.folder_id,
                    folder_path = excluded.folder_path,
                    position = excluded.position,
                    name = excluded.name,
                    name_fold = excluded.name_fold,
                    color = excluded.color,
                    empty_key_length = excluded.empty_key_length,
                    key_count = excluded.key_count,
                    key_length = excluded.key_length;
                """,
                [
                    SqliteParam.Text("@id", dict.Id),
                    SqliteParam.Int("@fid", folderId),
                    SqliteParam.Text("@fpath", dict.Folder),
                    SqliteParam.Int("@pos", position),
                    SqliteParam.Text("@name", dict.Name),
                    SqliteParam.Text("@nfold", LibraryHelpers.FoldForSearch(dict.Name)),
                    SqliteParam.Text("@color", color),
                    SqliteParam.Int("@elen", emptyLen),
                    SqliteParam.Int("@kcnt", dict.Keys.Count),
                    SqliteParam.Int("@klen", predominant),
                    SqliteParam.Int("@added_at", addedAt),
                ]),
        };

        foreach (var (len, (cnt, _)) in lengthStats)
        {
            headerStatements.Add(new("INSERT INTO dictionary_key_lengths (dictionary_id, key_length, count) VALUES (@id, @len, @cnt);",
                [SqliteParam.Text("@id", dict.Id), SqliteParam.Int("@len", len), SqliteParam.Int("@cnt", cnt)]));
        }
        foreach (var pair in LibraryHelpers.MaskToPairs(mask))
        {
            headerStatements.Add(new("INSERT INTO dictionary_hex_pairs (pair, dictionary_id) VALUES (@pair, @id);",
                [SqliteParam.Int("@pair", pair), SqliteParam.Text("@id", dict.Id)]));
        }
        await _conn.ExecuteBatchAsync(headerStatements, transactional: true, ct).ConfigureAwait(false);

        const int batchSize = 2000;
        for (var i = 0; i < dict.Keys.Count; i += batchSize)
        {
            var slice = dict.Keys.Skip(i).Take(batchSize).ToArray();
            await _conn.BulkInsertDictionaryKeysAsync("dictionary_keys", dict.Id, i, slice, ct).ConfigureAwait(false);
        }

        if (source == 0)
        {
            var rev = new List<SqliteStatement>();
            AppendRevisionBump(rev, 1, dict.Id, changeKind: 0, source: 0);
            await _conn.ExecuteBatchAsync(rev, transactional: true, ct).ConfigureAwait(false);
        }
    }
}
