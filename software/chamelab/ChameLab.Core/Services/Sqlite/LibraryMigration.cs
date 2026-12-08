using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Localization;
using ChameLab.Models;
using ChameLab.Protocol;

namespace ChameLab.Services.Sqlite;

internal sealed record MigrationSummary(
    int Cards,
    int Dictionaries,
    int Keys,
    int Folders,
    int KnownCards,
    long DurationMs);

/// <summary>
/// Streams legacy JSON stores (<c>cards</c>, <c>cardFolders</c>, <c>dictionaries</c>,
/// <c>dictionaryFolders</c>, <c>known-card-keys</c>) into <c>stg_*</c> tables, verifies
/// integrity, foreign keys, counts, and sample round-trips, and atomically publishes them.
/// </summary>
internal static class LibraryMigration
{
    private const int CardBatchSize = 100;
    private const int KeyBatchSize = 2000;

    public static async Task<MigrationSummary> MigrateAsync(
        ISqliteConnection conn,
        IStreamingJsonSource jsonSource,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        await conn.ExecuteBatchAsync(
        [
            new("CREATE TABLE IF NOT EXISTS library_metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);"),
            new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationStateKey), SqliteParam.Text("@v", LibraryDatabaseSchema.StateStaging)]),
            new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationErrorKey), SqliteParam.Text("@v", string.Empty)]),
        ], transactional: true, ct).ConfigureAwait(false);

        await conn.ExecuteBatchAsync(LibraryDatabaseSchema.DropStagingStatements(), transactional: true, ct).ConfigureAwait(false);
        await conn.ExecuteBatchAsync(LibraryDatabaseSchema.CreateMetadataAndMainSchemaStatements("stg_"), transactional: true, ct).ConfigureAwait(false);

        var cardFolders = new StagingFolderTracker(conn, section: 0);
        var dictFolders = new StagingFolderTracker(conn, section: 1);

        await LoadFoldersAsync(jsonSource, "cardFolders", cardFolders, ct).ConfigureAwait(false);
        await LoadFoldersAsync(jsonSource, "dictionaryFolders", dictFolders, ct).ConfigureAwait(false);

        var cardResult = await MigrateCardsAsync(conn, jsonSource, cardFolders, ct).ConfigureAwait(false);
        var dictResult = await MigrateDictionariesAsync(conn, jsonSource, dictFolders, ct).ConfigureAwait(false);
        var knownResult = await MigrateKnownKeysAsync(conn, jsonSource, ct).ConfigureAwait(false);

        await VerifyStagingAsync(conn, cardResult, dictResult, knownResult, cardFolders.Count + dictFolders.Count, ct)
            .ConfigureAwait(false);

        // Atomic publish: drop main tables, rename stg_* to main, recreate indexes, mark ready.
        var publish = new List<SqliteStatement>();
        publish.AddRange(LibraryDatabaseSchema.DropMainTablesStatements());
        publish.AddRange(LibraryDatabaseSchema.RenameStagingToMainStatements());
        publish.AddRange(LibraryDatabaseSchema.CreateMainIndexesStatements());
        publish.Add(new("CREATE TABLE IF NOT EXISTS library_changes (rev INTEGER PRIMARY KEY AUTOINCREMENT, section INTEGER NOT NULL CHECK (section IN (0, 1, 2, 3)), entity_id TEXT NOT NULL, change_kind INTEGER NOT NULL CHECK (change_kind IN (0, 1, 2, 3)), source INTEGER NOT NULL DEFAULT 0 CHECK (source IN (0, 1)), detail TEXT NULL);"));
        publish.Add(new("CREATE INDEX IF NOT EXISTS ix_library_changes_rev ON library_changes(rev);"));
        publish.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.SchemaVersionKey), SqliteParam.Text("@v", LibraryDatabaseSchema.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture))]));
        publish.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationStateKey), SqliteParam.Text("@v", LibraryDatabaseSchema.StateReady)]));
        publish.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationErrorKey), SqliteParam.Text("@v", string.Empty)]));
        publish.Add(new("INSERT OR IGNORE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.LibraryRevisionKey), SqliteParam.Text("@v", "0")]));
        publish.Add(new("INSERT OR IGNORE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.SyncConfirmedRevKey), SqliteParam.Text("@v", "0")]));

        var countsSummary = $"cards={cardResult.Count};dicts={dictResult.DictCount};keys={dictResult.KeyCount};folders={cardFolders.Count + dictFolders.Count};known={knownResult.CardCount}";
        publish.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
            [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationCountsKey), SqliteParam.Text("@v", countsSummary)]));

        await conn.ExecuteBatchAsync(publish, transactional: true, ct).ConfigureAwait(false);
        sw.Stop();
        return new MigrationSummary(cardResult.Count, dictResult.DictCount, dictResult.KeyCount,
            cardFolders.Count + dictFolders.Count, knownResult.CardCount, sw.ElapsedMilliseconds);
    }

    private static async Task LoadFoldersAsync(
        IStreamingJsonSource jsonSource,
        string key,
        StagingFolderTracker tracker,
        CancellationToken ct)
    {
        try
        {
            await using var stream = await jsonSource.OpenJsonAsync(key, ct).ConfigureAwait(false);
            if (stream is null) return;
            await using var reader = new AsyncJsonStreamReader(stream);
            await reader.InitializeAsync(ct).ConfigureAwait(false);

            if (!await TryEnterArrayAsync(reader, ct).ConfigureAwait(false)) return;
            while (true)
            {
                var token = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
                if (token is null) break;
                if (token == JsonTokenType.EndArray) { ConsumeToken(reader); break; }
                if (token == JsonTokenType.String)
                {
                    var path = ReadCurrentString(reader);
                    await tracker.EnsurePathAsync(path, ct).ConfigureAwait(false);
                }
                else
                {
                    await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            // Match legacy LoadFolders(): corrupt folder names only drop empty folders; items' folders still recreate theirs.
        }
    }

    private sealed record CardMigrationResult(int Count, CardSave? FirstSample, CardSave? LastSample);

    private static async Task<CardMigrationResult> MigrateCardsAsync(
        ISqliteConnection conn,
        IStreamingJsonSource jsonSource,
        StagingFolderTracker folders,
        CancellationToken ct)
    {
        await using var stream = await jsonSource.OpenJsonAsync("cards", ct).ConfigureAwait(false);
        if (stream is null) return new(0, null, null);

        try
        {
            await using var reader = new AsyncJsonStreamReader(stream);
            await reader.InitializeAsync(ct).ConfigureAwait(false);
            var hasArray = await TryEnterArrayAsync(reader, ct).ConfigureAwait(false);
            if (!hasArray) return new(0, null, null);

            var batch = new List<CardBulkInsertRow>(CardBatchSize);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var count = 0;
            CardSave? first = null;
            CardSave? last = null;

            while (true)
            {
                var token = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
                if (token is null) break;
                if (token == JsonTokenType.EndArray) { ConsumeToken(reader); break; }
                if (token == JsonTokenType.Null) { ConsumeToken(reader); continue; }
                if (token != JsonTokenType.StartObject)
                    throw new FormatException(Strings.Import_CardNotObject);

                using var doc = await ParseCurrentValueAsync(reader, ct).ConfigureAwait(false);
                var card = CardSaveFromElement(doc.RootElement);
                if (!seenIds.Add(card.Id)) card.Id = Guid.NewGuid().ToString();
                var folderId = await folders.EnsurePathAsync(card.Folder, ct).ConfigureAwait(false);
                card.Folder = folders.CanonicalPath(card.Folder);
                batch.Add(LibraryHelpers.ToCardRow(card, folderId, count + 1, addedAt: count + 1));
                count++;
                first ??= card;
                last = card;

                if (batch.Count >= CardBatchSize)
                {
                    await conn.BulkInsertCardsAsync("stg_cards", "stg_card_payloads", batch, ct).ConfigureAwait(false);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
                await conn.BulkInsertCardsAsync("stg_cards", "stg_card_payloads", batch, ct).ConfigureAwait(false);

            return new(count, first, last);
        }
        catch (OperationCanceledException) { throw; }
        catch (LibraryDatabaseException) { throw; }
        catch (Exception ex)
        {
            throw new LibraryDatabaseException(
                LibraryDatabaseErrorCode.CorruptSource,
                string.Format(Strings.Library_CardsLoadError, ex.Message),
                innerException: ex);
        }
    }

    private sealed record DictSample(string Id, int KeyCount, int KeyLength, byte[]? FirstKey, byte[]? LastKey);
    private sealed record DictMigrationResult(int DictCount, int KeyCount, int LengthRowCount, DictSample? FirstSample, DictSample? LastSample);

    private static async Task<DictMigrationResult> MigrateDictionariesAsync(
        ISqliteConnection conn,
        IStreamingJsonSource jsonSource,
        StagingFolderTracker folders,
        CancellationToken ct)
    {
        await using var stream = await jsonSource.OpenJsonAsync("dictionaries", ct).ConfigureAwait(false);
        if (stream is null) return new(0, 0, 0, null, null);

        try
        {
            await using var reader = new AsyncJsonStreamReader(stream);
            await reader.InitializeAsync(ct).ConfigureAwait(false);
            if (!await TryEnterArrayAsync(reader, ct).ConfigureAwait(false))
                return new(0, 0, 0, null, null);

            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var dictCount = 0;
            var totalKeys = 0;
            var totalLengthRows = 0;
            DictSample? firstSample = null;
            DictSample? lastSample = null;

            while (true)
            {
                var token = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
                if (token is null) break;
                if (token == JsonTokenType.EndArray) { ConsumeToken(reader); break; }
                if (token == JsonTokenType.Null) { ConsumeToken(reader); continue; }
                if (token != JsonTokenType.StartObject)
                    throw new FormatException(Strings.Import_DictNotObject);

                ConsumeToken(reader); // StartObject
                var (sample, lenRows) = await MigrateSingleDictionaryAsync(conn, reader, folders, seenIds, dictCount + 1, ct)
                    .ConfigureAwait(false);
                dictCount++;
                totalKeys += sample.KeyCount;
                totalLengthRows += lenRows;
                firstSample ??= sample;
                lastSample = sample;
            }

            return new(dictCount, totalKeys, totalLengthRows, firstSample, lastSample);
        }
        catch (OperationCanceledException) { throw; }
        catch (LibraryDatabaseException) { throw; }
        catch (Exception ex)
        {
            throw new LibraryDatabaseException(
                LibraryDatabaseErrorCode.CorruptSource,
                string.Format(Strings.Library_DictionariesLoadError, ex.Message),
                innerException: ex);
        }
    }

    private static async Task<(DictSample Sample, int LengthRows)> MigrateSingleDictionaryAsync(
        ISqliteConnection conn,
        AsyncJsonStreamReader reader,
        StagingFolderTracker folders,
        HashSet<string> seenIds,
        int position,
        CancellationToken ct)
    {
        string? explicitId = null;
        string? activeId = null;
        var name = string.Empty;
        var color = CardSave.DefaultColor;
        var folder = string.Empty;
        int? keyLengthRaw = null;
        string? typeName = null;

        var keyCount = 0;
        var lengthStats = new Dictionary<int, (int Count, int FirstPos)>();
        var mask = new ulong[4];
        byte[]? firstKey = null;
        byte[]? lastKey = null;
        var keyBatch = new List<byte[]>(KeyBatchSize);

        async Task EnsurePlaceholderAsync()
        {
            if (activeId is not null) return;
            var id = explicitId ?? Guid.NewGuid().ToString();
            if (!seenIds.Add(id)) id = Guid.NewGuid().ToString();
            activeId = id;
            await conn.ExecuteAsync(
                """
                INSERT INTO stg_dictionaries
                    (id, folder_id, folder_path, position, name, name_fold, color, empty_key_length, key_count, key_length, added_at)
                VALUES
                    (@id, NULL, '', @pos, '', '', @color, 6, 0, 6, @added_at);
                """,
                [
                    SqliteParam.Text("@id", activeId),
                    SqliteParam.Int("@pos", position),
                    SqliteParam.Text("@color", CardSave.DefaultColor),
                    SqliteParam.Int("@added_at", position),
                ], ct).ConfigureAwait(false);
        }

        while (true)
        {
            var token = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
            if (token is null) throw new FormatException(Strings.Import_DictNotObject);
            if (token == JsonTokenType.EndObject) { ConsumeToken(reader); break; }
            if (token != JsonTokenType.PropertyName) throw new FormatException(Strings.Import_DictNotObject);

            var prop = ReadCurrentString(reader);
            var valToken = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
            if (valToken is null) throw new FormatException(Strings.Import_DictNotObject);

            switch (prop)
            {
                case "id":
                    if (valToken == JsonTokenType.String) explicitId = ReadCurrentString(reader);
                    else if (valToken == JsonTokenType.Null) { ConsumeToken(reader); explicitId = null; }
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "name":
                    if (valToken == JsonTokenType.String) name = ReadCurrentString(reader);
                    else if (valToken == JsonTokenType.Null) { ConsumeToken(reader); name = string.Empty; }
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "color":
                    if (valToken == JsonTokenType.String) color = CardSave.NormalizeColor(ReadCurrentString(reader));
                    else if (valToken == JsonTokenType.Null) { ConsumeToken(reader); color = CardSave.DefaultColor; }
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "folder":
                    if (valToken == JsonTokenType.String) folder = FolderPath.Normalize(ReadCurrentString(reader));
                    else if (valToken == JsonTokenType.Null) { ConsumeToken(reader); folder = string.Empty; }
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "type":
                    if (valToken == JsonTokenType.String) typeName = ReadCurrentString(reader);
                    else if (valToken == JsonTokenType.Null) { ConsumeToken(reader); typeName = null; }
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "keyLength":
                    if (valToken == JsonTokenType.Number) keyLengthRaw = ReadCurrentInt32(reader);
                    else await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
                case "keys":
                    if (valToken == JsonTokenType.StartArray)
                    {
                        ConsumeToken(reader); // StartArray
                        await EnsurePlaceholderAsync().ConfigureAwait(false);
                        while (true)
                        {
                            var kToken = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
                            if (kToken is null) throw new FormatException(Strings.Import_DictNotObject);
                            if (kToken == JsonTokenType.EndArray) { ConsumeToken(reader); break; }
                            if (kToken != JsonTokenType.StartArray)
                            {
                                await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                                continue;
                            }
                            var bytes = await ReadByteArrayAsync(reader, ct).ConfigureAwait(false);
                            if (bytes.Length is < KeyDictionary.MinKeyLength or > KeyDictionary.MaxKeyLength)
                                throw new FormatException(Strings.Dictionaries_InvalidKeyLength);

                            firstKey ??= bytes;
                            lastKey = bytes;
                            if (lengthStats.TryGetValue(bytes.Length, out var s))
                                lengthStats[bytes.Length] = (s.Count + 1, s.FirstPos);
                            else
                                lengthStats[bytes.Length] = (1, keyCount);

                            LibraryHelpers.AccumulateHexPairs(mask, bytes);
                            keyBatch.Add(bytes);
                            keyCount++;

                            if (keyBatch.Count >= KeyBatchSize)
                            {
                                await conn.BulkInsertDictionaryKeysAsync("stg_dictionary_keys", activeId!, keyCount - keyBatch.Count, keyBatch, ct)
                                    .ConfigureAwait(false);
                                keyBatch.Clear();
                            }
                        }
                        if (keyBatch.Count > 0)
                        {
                            await conn.BulkInsertDictionaryKeysAsync("stg_dictionary_keys", activeId!, keyCount - keyBatch.Count, keyBatch, ct)
                                .ConfigureAwait(false);
                            keyBatch.Clear();
                        }
                    }
                    else
                    {
                        await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    }
                    break;
                default:
                    await SkipCurrentValueAsync(reader, ct).ConfigureAwait(false);
                    break;
            }
        }

        var emptyKeyLength = keyLengthRaw is { } kl
            ? (kl % 2 == 0 && kl / 2 is >= KeyDictionary.MinKeyLength and <= KeyDictionary.MaxKeyLength
                ? kl / 2
                : throw new FormatException(Strings.Dictionaries_InvalidKeyLength))
            : (typeName == nameof(KeyDictionaryType.T55xx) ? 4 : 6);

        var predominantLength = LibraryHelpers.PredominantKeyLength(lengthStats, emptyKeyLength);
        var folderId = await folders.EnsurePathAsync(folder, ct).ConfigureAwait(false);
        var canonicalFolder = folders.CanonicalPath(folder);

        var finalId = explicitId ?? activeId ?? Guid.NewGuid().ToString();
        if (activeId is null)
        {
            if (!seenIds.Add(finalId)) finalId = Guid.NewGuid().ToString();
        }
        else if (explicitId is not null && explicitId != activeId)
        {
            finalId = seenIds.Add(explicitId) ? explicitId : activeId;
        }

        var statements = new List<SqliteStatement>();
        if (activeId is null)
        {
            statements.Add(new(
                """
                INSERT INTO stg_dictionaries
                    (id, folder_id, folder_path, position, name, name_fold, color, empty_key_length, key_count, key_length, added_at)
                VALUES
                    (@id, @folder_id, @folder_path, @pos, @name, @name_fold, @color, @empty_len, @key_count, @key_len, @added_at);
                """,
                [
                    SqliteParam.Text("@id", finalId),
                    SqliteParam.Int("@folder_id", folderId),
                    SqliteParam.Text("@folder_path", canonicalFolder),
                    SqliteParam.Int("@pos", position),
                    SqliteParam.Text("@name", name),
                    SqliteParam.Text("@name_fold", LibraryHelpers.FoldForSearch(name)),
                    SqliteParam.Text("@color", color),
                    SqliteParam.Int("@empty_len", emptyKeyLength),
                    SqliteParam.Int("@key_count", keyCount),
                    SqliteParam.Int("@key_len", predominantLength),
                    SqliteParam.Int("@added_at", position),
                ]));
        }
        else
        {
            if (finalId != activeId)
            {
                // Re-key inserted keys if "id" appeared after "keys" in hand-crafted JSON.
                statements.Add(new(
                    """
                    INSERT INTO stg_dictionaries
                        (id, folder_id, folder_path, position, name, name_fold, color, empty_key_length, key_count, key_length, added_at)
                    VALUES
                        (@id, @folder_id, @folder_path, @pos, @name, @name_fold, @color, @empty_len, @key_count, @key_len, @added_at);
                    """,
                    [
                        SqliteParam.Text("@id", finalId),
                        SqliteParam.Int("@folder_id", folderId),
                        SqliteParam.Text("@folder_path", canonicalFolder),
                        SqliteParam.Int("@pos", position),
                        SqliteParam.Text("@name", name),
                        SqliteParam.Text("@name_fold", LibraryHelpers.FoldForSearch(name)),
                        SqliteParam.Text("@color", color),
                        SqliteParam.Int("@empty_len", emptyKeyLength),
                        SqliteParam.Int("@key_count", keyCount),
                        SqliteParam.Int("@key_len", predominantLength),
                        SqliteParam.Int("@added_at", position),
                    ]));
                statements.Add(new("UPDATE stg_dictionary_keys SET dictionary_id = @new_id WHERE dictionary_id = @old_id;",
                    [SqliteParam.Text("@new_id", finalId), SqliteParam.Text("@old_id", activeId)]));
                statements.Add(new("DELETE FROM stg_dictionaries WHERE id = @old_id;",
                    [SqliteParam.Text("@old_id", activeId)]));
            }
            else
            {
                statements.Add(new(
                    """
                    UPDATE stg_dictionaries
                    SET folder_id = @folder_id, folder_path = @folder_path, name = @name, name_fold = @name_fold,
                        color = @color, empty_key_length = @empty_len, key_count = @key_count, key_length = @key_len
                    WHERE id = @id;
                    """,
                    [
                        SqliteParam.Text("@id", finalId),
                        SqliteParam.Int("@folder_id", folderId),
                        SqliteParam.Text("@folder_path", canonicalFolder),
                        SqliteParam.Text("@name", name),
                        SqliteParam.Text("@name_fold", LibraryHelpers.FoldForSearch(name)),
                        SqliteParam.Text("@color", color),
                        SqliteParam.Int("@empty_len", emptyKeyLength),
                        SqliteParam.Int("@key_count", keyCount),
                        SqliteParam.Int("@key_len", predominantLength),
                    ]));
            }
        }

        foreach (var (len, (cnt, _)) in lengthStats)
        {
            statements.Add(new(
                "INSERT INTO stg_dictionary_key_lengths (dictionary_id, key_length, count) VALUES (@id, @len, @cnt);",
                [SqliteParam.Text("@id", finalId), SqliteParam.Int("@len", len), SqliteParam.Int("@cnt", cnt)]));
        }

        foreach (var pair in LibraryHelpers.MaskToPairs(mask))
        {
            statements.Add(new(
                "INSERT INTO stg_dictionary_hex_pairs (pair, dictionary_id) VALUES (@pair, @id);",
                [SqliteParam.Int("@pair", pair), SqliteParam.Text("@id", finalId)]));
        }

        await conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        return (new DictSample(finalId, keyCount, predominantLength, firstKey, lastKey), lengthStats.Count);
    }

    private sealed record KnownMigrationResult(int CardCount, int MifareKeyCount, int PositionCount, int PasswordCount);

    private static async Task<KnownMigrationResult> MigrateKnownKeysAsync(
        ISqliteConnection conn,
        IStreamingJsonSource jsonSource,
        CancellationToken ct)
    {
        await using var stream = await jsonSource.OpenJsonAsync(KnownCardKeys.Id, ct).ConfigureAwait(false);
        if (stream is null) return new(0, 0, 0, 0);

        try
        {
            await using var reader = new AsyncJsonStreamReader(stream);
            await reader.InitializeAsync(ct).ConfigureAwait(false);

            var rootToken = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
            if (rootToken is null || rootToken == JsonTokenType.Null) return new(0, 0, 0, 0);
            if (rootToken != JsonTokenType.StartObject)
                throw new FormatException(Strings.Keys_ExpectedGrouped);

            using var doc = await ParseCurrentValueAsync(reader, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            var entries = ParseKnownEntries(root);

            var statements = new List<SqliteStatement>();
            var keyCount = 0;
            var posCount = 0;
            var pwdCount = 0;

            foreach (var (id, entry) in entries)
            {
                var uidBytes = Convert.FromHexString(id.Uid);
                var familyInt = (int)id.Family;
                statements.Add(new(
                    "INSERT INTO stg_known_cards (family, uid, uid_hex, tag) VALUES (@family, @uid, @uid_hex, @tag);",
                    [
                        SqliteParam.Int("@family", familyInt),
                        SqliteParam.Blob("@uid", uidBytes),
                        SqliteParam.Text("@uid_hex", id.Uid),
                        SqliteParam.Int("@tag", entry.Tag is { } t ? (int)t : null),
                    ]));

                if (id.Family == KnownCardFamily.MifareClassic)
                {
                    for (var i = 0; i < entry.Keys.Count; i++)
                    {
                        var keyBytes = Convert.FromHexString(entry.Keys[i]);
                        statements.Add(new(
                            "INSERT INTO stg_known_mifare_keys (family, uid, key, position) VALUES (0, @uid, @key, @pos);",
                            [
                                SqliteParam.Blob("@uid", uidBytes),
                                SqliteParam.Blob("@key", keyBytes),
                                SqliteParam.Int("@pos", i),
                            ]));
                        keyCount++;
                    }
                    foreach (var pos in entry.Positions)
                    {
                        var keyBytes = Convert.FromHexString(pos.Key);
                        statements.Add(new(
                            "INSERT INTO stg_known_mifare_positions (family, uid, sector, key_type, key) VALUES (0, @uid, @sector, @key_type, @key);",
                            [
                                SqliteParam.Blob("@uid", uidBytes),
                                SqliteParam.Int("@sector", pos.Sector),
                                SqliteParam.Int("@key_type", pos.KeyType == MfKeyType.A ? 0 : 1),
                                SqliteParam.Blob("@key", keyBytes),
                            ]));
                        posCount++;
                    }
                }
                else if (entry.Password is { } pwdHex)
                {
                    statements.Add(new(
                        "INSERT INTO stg_known_passwords (family, uid, password) VALUES (@family, @uid, @pwd);",
                        [
                            SqliteParam.Int("@family", familyInt),
                            SqliteParam.Blob("@uid", uidBytes),
                            SqliteParam.Blob("@pwd", Convert.FromHexString(pwdHex)),
                        ]));
                    pwdCount++;
                }

                if (statements.Count >= 1000)
                {
                    await conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
                    statements.Clear();
                }
            }

            if (statements.Count > 0)
                await conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);

            return new(entries.Count, keyCount, posCount, pwdCount);
        }
        catch (OperationCanceledException) { throw; }
        catch (LibraryDatabaseException) { throw; }
        catch (Exception ex)
        {
            throw new LibraryDatabaseException(
                LibraryDatabaseErrorCode.CorruptSource,
                string.Format(Strings.Library_KnownKeysLoadError, ex.Message),
                innerException: ex);
        }
    }

    private sealed record KnownEntry(TagSpecificType? Tag, List<string> Keys, string? Password)
    {
        public List<(int Sector, MfKeyType KeyType, string Key)> Positions { get; } = [];
    }

    private static Dictionary<KnownCardId, KnownEntry> ParseKnownEntries(JsonElement root)
    {
        if (root.TryGetProperty("version", out var verEl))
        {
            if (verEl.ValueKind != JsonValueKind.Number || verEl.GetInt32() != 2
                || !root.TryGetProperty("cards", out var cardsEl) || cardsEl.ValueKind != JsonValueKind.Array)
                throw new FormatException(Strings.Keys_ExpectedGrouped);

            var result = new Dictionary<KnownCardId, KnownEntry>();
            foreach (var card in cardsEl.EnumerateArray())
            {
                if (card.ValueKind != JsonValueKind.Object) throw new FormatException(Strings.Keys_InvalidUidGroup);
                var familyName = card.TryGetProperty("family", out var fEl) && fEl.ValueKind == JsonValueKind.String ? fEl.GetString() : null;
                var family = KnownCardFamilies.All.Cast<KnownCardFamily?>().FirstOrDefault(f => f!.Value.JsonName() == familyName)
                    ?? throw new FormatException(Strings.Keys_InvalidUidGroup);
                var uidStr = card.TryGetProperty("uid", out var uEl) && uEl.ValueKind == JsonValueKind.String ? uEl.GetString() : null;
                var uid = ParseUid(uidStr);
                TagSpecificType? tag = null;
                if (card.TryGetProperty("tag", out var tEl) && tEl.ValueKind == JsonValueKind.String
                    && Enum.TryParse<TagSpecificType>(tEl.GetString(), out var parsedTag)
                    && KnownCardFamilies.Of(parsedTag) == family)
                    tag = parsedTag;

                var id = new KnownCardId(family, uid);
                if (family == KnownCardFamily.MifareClassic)
                {
                    if (!card.TryGetProperty("keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Array)
                        throw new FormatException(Strings.Keys_InvalidUidGroup);
                    var entry = GetOrCreateMifareEntry(result, id, tag);
                    AddKeys(entry, keysEl);
                    if (card.TryGetProperty("sectors", out var secEl) && secEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var pEl in secEl.EnumerateArray())
                        {
                            var sector = pEl.TryGetProperty("sector", out var sEl) && sEl.ValueKind == JsonValueKind.Number ? sEl.GetInt32() : -1;
                            var type = pEl.TryGetProperty("type", out var ktEl) && ktEl.ValueKind == JsonValueKind.String ? ktEl.GetString() : null;
                            var keyStr = pEl.TryGetProperty("key", out var kEl) && kEl.ValueKind == JsonValueKind.String ? kEl.GetString() : "";
                            var keyBytes = Convert.FromHexString(keyStr ?? "");
                            if (sector is < 0 or >= 40 || type is not ("A" or "B") || keyBytes.Length != 6)
                                throw new FormatException(Strings.Keys_InvalidKey);
                            var hex = Convert.ToHexString(keyBytes);
                            if (!entry.Keys.Contains(hex)) entry.Keys.Add(hex);
                            var kt = type == "A" ? MfKeyType.A : MfKeyType.B;
                            entry.Positions.RemoveAll(p => p.Sector == sector && p.KeyType == kt);
                            entry.Positions.Add((sector, kt, hex));
                        }
                    }
                }
                else
                {
                    var pwdStr = card.TryGetProperty("password", out var pEl) && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
                    result[id] = new KnownEntry(tag, new List<string>(), ParsePassword(pwdStr));
                }
            }
            return result;
        }

        // Legacy v1
        var legacy = new Dictionary<KnownCardId, KnownEntry>();
        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name == KnownCardKeys.LegacyPasswordsSection)
            {
                if (prop.Value.ValueKind != JsonValueKind.Object)
                    throw new FormatException(Strings.Keys_InvalidPasswordSection);
                foreach (var p in prop.Value.EnumerateObject())
                {
                    var uid = ParseUid(p.Name);
                    var pwd = ParsePassword(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null);
                    legacy[new KnownCardId(KnownCardFamily.Ultralight, uid)] = new KnownEntry(null, new List<string>(), pwd);
                }
                continue;
            }
            if (prop.Value.ValueKind != JsonValueKind.Array)
                throw new FormatException(Strings.Keys_InvalidUidGroup);
            var id = new KnownCardId(KnownCardFamily.MifareClassic, ParseUid(prop.Name));
            var entry = GetOrCreateMifareEntry(legacy, id, null);
            AddKeys(entry, prop.Value);
        }
        return legacy;
    }

    private static KnownEntry GetOrCreateMifareEntry(Dictionary<KnownCardId, KnownEntry> map, KnownCardId id, TagSpecificType? tag)
    {
        if (!map.TryGetValue(id, out var entry))
            map[id] = entry = new KnownEntry(tag, new List<string>(), null);
        return entry;
    }

    private static void AddKeys(KnownEntry entry, JsonElement keysEl)
    {
        var seen = entry.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var k in keysEl.EnumerateArray())
        {
            var bytes = Convert.FromHexString((k.ValueKind == JsonValueKind.String ? k.GetString() : null) ?? "");
            if (bytes.Length != 6) throw new FormatException(Strings.Keys_InvalidKey);
            var hex = Convert.ToHexString(bytes);
            if (seen.Add(hex)) entry.Keys.Add(hex);
        }
    }

    private static string ParseUid(string? uid)
    {
        var normalized = Convert.ToHexString(Convert.FromHexString(uid ?? ""));
        if (normalized.Length == 0) throw new FormatException(Strings.Keys_InvalidUidGroup);
        return normalized;
    }

    private static string ParsePassword(string? pwd)
    {
        var bytes = Convert.FromHexString(pwd ?? "");
        if (bytes.Length != 4) throw new FormatException(Strings.Keys_InvalidPassword);
        return Convert.ToHexString(bytes);
    }

    private static async Task VerifyStagingAsync(
        ISqliteConnection conn,
        CardMigrationResult cards,
        DictMigrationResult dicts,
        KnownMigrationResult known,
        int expectedFolders,
        CancellationToken ct)
    {
        var quickCheck = await conn.QueryAsync("PRAGMA quick_check;", ct: ct).ConfigureAwait(false);
        if (quickCheck.Count == 0 || !string.Equals(quickCheck[0].GetString(0), "ok", StringComparison.OrdinalIgnoreCase))
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "SQLite quick_check failed.");

        var fkCheck = await conn.QueryAsync("PRAGMA foreign_key_check;", ct: ct).ConfigureAwait(false);
        if (fkCheck.Count > 0)
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, $"SQLite foreign_key_check failed ({fkCheck.Count} rows).");

        var counts = await conn.QueryAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM stg_cards),
                (SELECT COUNT(*) FROM stg_card_payloads),
                (SELECT COUNT(*) FROM stg_dictionaries),
                (SELECT COUNT(*) FROM stg_dictionary_keys),
                (SELECT COUNT(*) FROM stg_dictionary_key_lengths),
                (SELECT COUNT(*) FROM stg_library_folders),
                (SELECT COUNT(*) FROM stg_known_cards),
                (SELECT COUNT(*) FROM stg_known_mifare_keys),
                (SELECT COUNT(*) FROM stg_known_mifare_positions),
                (SELECT COUNT(*) FROM stg_known_passwords);
            """, ct: ct).ConfigureAwait(false);

        var row = counts[0];
        if (row.GetInt32(0) != cards.Count
            || row.GetInt32(1) != cards.Count
            || row.GetInt32(2) != dicts.DictCount
            || row.GetInt32(3) != dicts.KeyCount
            || row.GetInt32(4) != dicts.LengthRowCount
            || row.GetInt32(5) != expectedFolders
            || row.GetInt32(6) != known.CardCount
            || row.GetInt32(7) != known.MifareKeyCount
            || row.GetInt32(8) != known.PositionCount
            || row.GetInt32(9) != known.PasswordCount)
        {
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Migration count verification failed.");
        }

        // Round-trip sanity check on first & last card and dictionary samples.
        if (cards.FirstSample is { } firstCard)
            await VerifyCardRoundTripAsync(conn, firstCard, ct).ConfigureAwait(false);
        if (cards.LastSample is { } lastCard && lastCard.Id != cards.FirstSample?.Id)
            await VerifyCardRoundTripAsync(conn, lastCard, ct).ConfigureAwait(false);
        if (dicts.FirstSample is { } firstDict)
            await VerifyDictRoundTripAsync(conn, firstDict, ct).ConfigureAwait(false);
        if (dicts.LastSample is { } lastDict && lastDict.Id != dicts.FirstSample?.Id)
            await VerifyDictRoundTripAsync(conn, lastDict, ct).ConfigureAwait(false);
    }

    private static async Task VerifyCardRoundTripAsync(ISqliteConnection conn, CardSave expected, CancellationToken ct)
    {
        var rows = await conn.QueryAsync(
            "SELECT c.content_hash, p.payload_json FROM stg_cards c JOIN stg_card_payloads p ON p.card_id = c.id WHERE c.id = @id;",
            [SqliteParam.Text("@id", expected.Id)], ct).ConfigureAwait(false);
        if (rows.Count != 1)
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Card round-trip verification missing row.");
        var actual = CardSave.FromJson(rows[0].GetString(1));
        if (!CardSave.ContentEquals(expected, actual) || rows[0].GetString(0) != expected.ContentHash())
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Card round-trip verification mismatch.");
    }

    private static async Task VerifyDictRoundTripAsync(ISqliteConnection conn, DictSample expected, CancellationToken ct)
    {
        var rows = await conn.QueryAsync(
            "SELECT key_count, key_length FROM stg_dictionaries WHERE id = @id;",
            [SqliteParam.Text("@id", expected.Id)], ct).ConfigureAwait(false);
        if (rows.Count != 1 || rows[0].GetInt32(0) != expected.KeyCount || rows[0].GetInt32(1) != expected.KeyLength)
            throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Dictionary round-trip verification mismatch.");
        if (expected.FirstKey is { } fk)
        {
            var kRows = await conn.QueryAsync(
                "SELECT key FROM stg_dictionary_keys WHERE dictionary_id = @id AND position = 0;",
                [SqliteParam.Text("@id", expected.Id)], ct).ConfigureAwait(false);
            if (kRows.Count != 1 || !kRows[0].GetBlob(0).AsSpan().SequenceEqual(fk))
                throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Dictionary first-key verification mismatch.");
        }
        if (expected.LastKey is { } lk)
        {
            var kRows = await conn.QueryAsync(
                "SELECT key FROM stg_dictionary_keys WHERE dictionary_id = @id AND position = @pos;",
                [SqliteParam.Text("@id", expected.Id), SqliteParam.Int("@pos", expected.KeyCount - 1)], ct).ConfigureAwait(false);
            if (kRows.Count != 1 || !kRows[0].GetBlob(0).AsSpan().SequenceEqual(lk))
                throw new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, "Dictionary last-key verification mismatch.");
        }
    }

    // ---- Folder helper for staging ---------------------------------------

    private sealed class StagingFolderTracker(ISqliteConnection conn, int section)
    {
        private readonly Dictionary<string, (long Id, string Path)> _byFold = new(StringComparer.Ordinal);
        public int Count => _byFold.Count;

        public string CanonicalPath(string? path)
        {
            var norm = FolderPath.Normalize(path);
            if (norm.Length == 0) return string.Empty;
            return _byFold.TryGetValue(LibraryHelpers.FoldForSearch(norm), out var entry) ? entry.Path : norm;
        }

        public async Task<long?> EnsurePathAsync(string? rawPath, CancellationToken ct)
        {
            var norm = FolderPath.Normalize(rawPath);
            if (norm.Length == 0) return null;

            long? parentId = null;
            var currentPath = string.Empty;
            foreach (var segment in norm.Split(FolderPath.Separator, StringSplitOptions.RemoveEmptyEntries))
            {
                var nextPath = FolderPath.Combine(currentPath, segment);
                var foldPath = LibraryHelpers.FoldForSearch(nextPath);
                if (_byFold.TryGetValue(foldPath, out var existing))
                {
                    parentId = existing.Id;
                    currentPath = existing.Path;
                    continue;
                }

                var nameFold = LibraryHelpers.FoldForSearch(segment);
                await conn.ExecuteAsync(
                    """
                    INSERT INTO stg_library_folders (section, parent_id, name, name_fold, path, path_fold)
                    VALUES (@section, @parent_id, @name, @name_fold, @path, @path_fold);
                    """,
                    [
                        SqliteParam.Int("@section", section),
                        SqliteParam.Int("@parent_id", parentId),
                        SqliteParam.Text("@name", segment),
                        SqliteParam.Text("@name_fold", nameFold),
                        SqliteParam.Text("@path", nextPath),
                        SqliteParam.Text("@path_fold", foldPath),
                    ], ct).ConfigureAwait(false);

                var idRows = await conn.QueryAsync(
                    "SELECT id FROM stg_library_folders WHERE section = @section AND path_fold = @path_fold;",
                    [SqliteParam.Int("@section", section), SqliteParam.Text("@path_fold", foldPath)], ct).ConfigureAwait(false);
                var id = idRows[0].GetInt64(0);
                _byFold[foldPath] = (id, nextPath);
                parentId = id;
                currentPath = nextPath;
            }
            return parentId;
        }
    }

    // ---- Streaming Utf8JsonReader helpers --------------------------------

    private static async Task<bool> TryEnterArrayAsync(AsyncJsonStreamReader reader, CancellationToken ct)
    {
        var token = await ReadNextTokenAsync(reader, ct).ConfigureAwait(false);
        if (token is null) return false;
        if (token == JsonTokenType.Null) { ConsumeToken(reader); return false; }
        if (token != JsonTokenType.StartArray)
            throw new FormatException("Expected JSON array.");
        ConsumeToken(reader);
        return true;
    }

    private static void ConsumeToken(AsyncJsonStreamReader stream)
    {
        var r = stream.CreateReader();
        if (!r.Read()) throw new FormatException("Unexpected EOF consuming JSON token.");
        stream.Commit(r);
    }

    private static async ValueTask<JsonTokenType?> ReadNextTokenAsync(AsyncJsonStreamReader stream, CancellationToken ct)
    {
        while (true)
        {
            if (TryPeekTokenInBuffer(stream, out var token, out var consumed))
                return token;
            if (consumed == 0 && !await stream.RefillAsync(ct).ConfigureAwait(false))
                return null;
            if (consumed == 0) continue;
        }
    }

    private static bool TryPeekTokenInBuffer(AsyncJsonStreamReader stream, out JsonTokenType token, out long bytesConsumed)
    {
        var r = stream.CreateReader();
        if (r.Read())
        {
            token = r.TokenType;
            bytesConsumed = r.BytesConsumed;
            return true;
        }
        bytesConsumed = r.BytesConsumed;
        if (bytesConsumed > 0) stream.Commit(r);
        token = default;
        return false;
    }

    private static string ReadCurrentString(AsyncJsonStreamReader stream)
    {
        var r = stream.CreateReader();
        if (!r.Read()) throw new FormatException("Unexpected EOF reading JSON string.");
        var s = r.GetString() ?? string.Empty;
        stream.Commit(r);
        return s;
    }

    private static int ReadCurrentInt32(AsyncJsonStreamReader stream)
    {
        var r = stream.CreateReader();
        if (!r.Read()) throw new FormatException("Unexpected EOF reading JSON int.");
        var v = r.GetInt32();
        stream.Commit(r);
        return v;
    }

    private static async Task<byte[]> ReadByteArrayAsync(AsyncJsonStreamReader stream, CancellationToken ct)
    {
        // Current token is StartArray (uncommitted in stream; consume it first).
        var r = stream.CreateReader();
        if (!r.Read() || r.TokenType != JsonTokenType.StartArray)
            throw new FormatException("Expected byte array.");
        stream.Commit(r);

        var bytes = new List<byte>(16);
        while (true)
        {
            var t = await ReadNextTokenAsync(stream, ct).ConfigureAwait(false);
            if (t is null) throw new FormatException("Unexpected EOF in byte array.");
            if (t == JsonTokenType.EndArray)
            {
                var end = stream.CreateReader();
                end.Read();
                stream.Commit(end);
                return bytes.ToArray();
            }
            if (t == JsonTokenType.Number)
            {
                bytes.Add((byte)ReadCurrentInt32(stream));
            }
            else
            {
                await SkipCurrentValueAsync(stream, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task SkipCurrentValueAsync(AsyncJsonStreamReader stream, CancellationToken ct)
    {
        while (true)
        {
            if (TrySkipInBuffer(stream)) return;
            if (!await stream.RefillAsync(ct).ConfigureAwait(false))
                throw new FormatException("Unexpected EOF while skipping JSON value.");
        }
    }

    private static bool TrySkipInBuffer(AsyncJsonStreamReader stream)
    {
        var r = stream.CreateReader();
        if (!r.Read()) return false;
        if (r.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            if (!r.TrySkip()) return false;
        }
        stream.Commit(r);
        return true;
    }

    private static async Task<JsonDocument> ParseCurrentValueAsync(AsyncJsonStreamReader stream, CancellationToken ct)
    {
        while (true)
        {
            var r = stream.CreateReader();
            if (r.Read() && JsonDocument.TryParseValue(ref r, out var doc))
            {
                stream.Commit(r);
                return doc;
            }
            if (!await stream.RefillAsync(ct).ConfigureAwait(false))
                throw new FormatException("Unexpected EOF while parsing JSON object.");
        }
    }

    private static CardSave CardSaveFromElement(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Object)
            throw new FormatException(Strings.Import_CardNotObject);

        var card = new CardSave
        {
            Id = o.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() ?? Guid.NewGuid().ToString() : Guid.NewGuid().ToString(),
            Name = o.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String ? nameEl.GetString() ?? string.Empty : string.Empty,
            Uid = Hex.Parse(o.TryGetProperty("uid", out var uidEl) && uidEl.ValueKind == JsonValueKind.String ? uidEl.GetString() ?? string.Empty : string.Empty),
            Sak = o.TryGetProperty("sak", out var sakEl) && sakEl.ValueKind == JsonValueKind.Number ? (byte)sakEl.GetInt32() : (byte)0,
            Atqa = o.TryGetProperty("atqa", out var atqaEl) ? BytesFromArray(atqaEl) : Array.Empty<byte>(),
            Ats = o.TryGetProperty("ats", out var atsEl) ? BytesFromArray(atsEl) : Array.Empty<byte>(),
            Tag = o.TryGetProperty("tag", out var tagEl) ? ParseTag(tagEl) : TagSpecificType.Undefined,
            Color = CardSave.NormalizeColor(o.TryGetProperty("color", out var colEl) && colEl.ValueKind == JsonValueKind.String ? colEl.GetString() : null),
            Folder = CardSave.NormalizeFolder(o.TryGetProperty("folder", out var folEl) && folEl.ValueKind == JsonValueKind.String ? folEl.GetString() : null),
        };
        card.Atqa = CardTags.FixSwappedAtqa(card.Tag, card.Atqa);

        if (o.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in dataEl.EnumerateArray())
                card.Data.Add(BytesFromArray(row));
        }

        if (o.TryGetProperty("extra", out var extraEl) && extraEl.ValueKind == JsonValueKind.Object)
        {
            if (extraEl.TryGetProperty("mifareInfo", out var miEl) && miEl.ValueKind != JsonValueKind.Null)
                card.Extra.MifareInfo = MifareCardInfo.FromJson(JsonNode.Parse(miEl.GetRawText()));
            if (extraEl.TryGetProperty("ultralightSignature", out var sigEl))
                card.Extra.UltralightSignature = BytesFromArray(sigEl);
            if (extraEl.TryGetProperty("ultralightVersion", out var verEl))
                card.Extra.UltralightVersion = BytesFromArray(verEl);
            if (extraEl.TryGetProperty("ultralightCounters", out var ctrEl) && ctrEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in ctrEl.EnumerateArray())
                    card.Extra.UltralightCounters.Add(c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0);
            }
            if (extraEl.TryGetProperty("unknownKeyA", out var ukaEl))
                card.Extra.UnknownKeyA = SectorsFromArray(ukaEl);
            if (extraEl.TryGetProperty("unknownKeyB", out var ukbEl))
                card.Extra.UnknownKeyB = SectorsFromArray(ukbEl);
        }

        return card;
    }

    private static byte[] BytesFromArray(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return Array.Empty<byte>();
        var list = new List<byte>(el.GetArrayLength());
        foreach (var item in el.EnumerateArray())
            list.Add(item.ValueKind == JsonValueKind.Number ? (byte)item.GetInt32() : (byte)0);
        return list.ToArray();
    }

    private static List<int> SectorsFromArray(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return new List<int>();
        var set = new SortedSet<int>();
        foreach (var item in el.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Number && item.GetInt32() is >= 0 and var s) set.Add(s);
        return set.ToList();
    }

    private static TagSpecificType ParseTag(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n) && Enum.IsDefined(typeof(TagSpecificType), (ushort)n))
            return (TagSpecificType)n;
        if (el.ValueKind == JsonValueKind.String && Enum.TryParse<TagSpecificType>(el.GetString(), true, out var t))
            return t;
        return TagSpecificType.Undefined;
    }
}
