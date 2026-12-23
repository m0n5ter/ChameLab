using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;

namespace ChameLab.Services.Sqlite;

public enum LibraryStoreState
{
    Opening,
    Migrating,
    Ready,
    Error,
}

public sealed record LibraryChangeRecord(
    long Rev,
    int Section,
    string EntityId,
    int ChangeKind,
    int Source,
    string? Detail);

/// <summary>
/// Shared SQLite repository and lifecycle state machine (<c>Opening → Migrating → Ready | Error</c>)
/// backing <see cref="CardLibrary"/>, <see cref="DictionaryLibrary"/>, and <see cref="KnownCardKeys"/>.
/// </summary>
public sealed partial class LibraryStore : IAsyncDisposable
{
    private static readonly ConditionalWeakTable<IKeyValueStore, LibraryStore> StoreMap = new();

    private readonly ISqliteConnection _conn;
    private readonly IStreamingJsonSource _jsonSource;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private TaskCompletionSource<bool> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _payloadReadsCount;
    private long _materializedKeysCount;
    private volatile LibraryStoreState _state = LibraryStoreState.Opening;
    private volatile bool _disposed;

    public LibraryStore(
        IKeyValueStore kvStore,
        ISqliteConnection? connection = null,
        IStreamingJsonSource? jsonSource = null)
    {
        KeyValueStore = kvStore;
        _conn = connection ?? (AppServices.SqliteFactory?.Create(kvStore)
            ?? throw new InvalidOperationException("No SQLite connection factory is registered."));
        _jsonSource = jsonSource ?? new DefaultStreamingJsonSource(kvStore);
    }

    public static LibraryStore For(IKeyValueStore store) =>
        StoreMap.GetValue(store, static s => new LibraryStore(s));

    public IKeyValueStore KeyValueStore
    {
        get;
    }

    public LibraryStoreState State => _state;
    public bool IsReady => _state == LibraryStoreState.Ready;
    public string? ErrorMessage { get; private set; }
    public LibraryDatabaseErrorCode ErrorCode { get; private set; }
    public string? MigrationCountsSummary { get; private set; }
    public long OpenDurationMs { get; private set; }
    public long MigrationDurationMs { get; private set; }
    public long PayloadReadsCount => Interlocked.Read(ref _payloadReadsCount);
    public long MaterializedKeysCount => Interlocked.Read(ref _materializedKeysCount);

    public Action<string>? DiagnosticSink { get; set; }

    public event Action? StateChanged;
    public event Action? CardsChanged;
    public event Action? DictionariesChanged;
    public event Action? KnownKeysChanged;
    internal event Action? KnownKeysLocallyChanged;
    public event Action<string, string>? CardFolderRelocated;
    public event Action<string, string>? DictionaryFolderRelocated;

    public bool IsApplyingSync { get; private set; }
    internal object? ActiveSyncToken { get; set; }

    public void ResetDiagnosticCounters()
    {
        Interlocked.Exchange(ref _payloadReadsCount, 0);
        Interlocked.Exchange(ref _materializedKeysCount, 0);
    }

    private void RecordDiagnostic(string message)
    {
        try { DiagnosticSink?.Invoke(message); }
        catch { /* best effort */ }
    }

    private void SetState(LibraryStoreState state, LibraryDatabaseErrorCode errorCode = LibraryDatabaseErrorCode.None, string? errorMessage = null)
    {
        _state = state;
        ErrorCode = errorCode;
        ErrorMessage = errorMessage;
        if (state == LibraryStoreState.Ready)
            _readyTcs.TrySetResult(true);
        else if (state == LibraryStoreState.Error)
            _readyTcs.TrySetException(new LibraryDatabaseException(errorCode, errorMessage ?? "Library error"));
        StateChanged?.Invoke();
    }

    public async Task OpenAndMigrateAsync(CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        var preservingReadyDatabase = false;
        try
        {
            if (_state == LibraryStoreState.Ready) return;
            if (_state == LibraryStoreState.Error)
                _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var sw = Stopwatch.StartNew();
            SetState(LibraryStoreState.Opening);
            RecordDiagnostic("Library store opening");

            await _conn.OpenAsync(CultureInfo.CurrentCulture.Name, ct).ConfigureAwait(false);

            await _conn.ExecuteBatchAsync(
            [
                new("CREATE TABLE IF NOT EXISTS library_metadata (key TEXT PRIMARY KEY, value TEXT NOT NULL);"),
            ], transactional: true, ct).ConfigureAwait(false);

            var meta = await ReadMetadataAsync(ct).ConfigureAwait(false);
            var migrationState = meta.GetValueOrDefault(LibraryDatabaseSchema.MigrationStateKey);
            var schemaVersion = meta.GetValueOrDefault(LibraryDatabaseSchema.SchemaVersionKey);
            preservingReadyDatabase = migrationState == LibraryDatabaseSchema.StateReady;

            if (migrationState == LibraryDatabaseSchema.StateReady && schemaVersion == "1")
            {
                // Upgrade the database in place; never reimport stale legacy JSON over saved cards.
                var upgrade = new List<SqliteStatement>
                {
                    new("ALTER TABLE cards ADD COLUMN identity_keys_hash TEXT NULL;"),
                };
                var offset = 0;
                while (true)
                {
                    var rows = await _conn.QueryAsync(
                        "SELECT card_id, payload_json FROM card_payloads ORDER BY card_id LIMIT 100 OFFSET @offset;",
                        [SqliteParam.Int("@offset", offset)], ct).ConfigureAwait(false);
                    foreach (var row in rows)
                        upgrade.Add(new("UPDATE cards SET identity_keys_hash = @hash WHERE id = @id;",
                            [SqliteParam.Text("@hash", CardSave.FromJson(row.GetString(1)).IdentityKeysHash()),
                             SqliteParam.Text("@id", row.GetString(0))]));
                    if (rows.Count < 100) break;
                    offset += rows.Count;
                }
                upgrade.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, '2');",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.SchemaVersionKey)]));
                await _conn.ExecuteBatchAsync(upgrade, transactional: true, ct).ConfigureAwait(false);
                schemaVersion = "2";
            }

            if (migrationState == LibraryDatabaseSchema.StateReady && schemaVersion == "2")
            {
                var upgrade = new List<SqliteStatement>();
                if (!await HasColumnAsync("cards", "added_at", ct).ConfigureAwait(false))
                    upgrade.Add(new("ALTER TABLE cards ADD COLUMN added_at INTEGER NOT NULL DEFAULT 0;"));
                if (!await HasColumnAsync("dictionaries", "added_at", ct).ConfigureAwait(false))
                    upgrade.Add(new("ALTER TABLE dictionaries ADD COLUMN added_at INTEGER NOT NULL DEFAULT 0;"));
                upgrade.Add(new("UPDATE cards SET added_at = rowid WHERE added_at = 0;"));
                upgrade.Add(new("UPDATE dictionaries SET added_at = rowid WHERE added_at = 0;"));
                upgrade.Add(new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, '3');",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.SchemaVersionKey)]));
                await _conn.ExecuteBatchAsync(upgrade, transactional: true, ct).ConfigureAwait(false);
                schemaVersion = "3";
            }

            if (migrationState == LibraryDatabaseSchema.StateReady && schemaVersion == "3")
            {
                await BackfillCardGuidsAsync(ct).ConfigureAwait(false);
                schemaVersion = "4";
            }

            if (migrationState == LibraryDatabaseSchema.StateReady
                && schemaVersion == LibraryDatabaseSchema.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture))
            {
                await _conn.ExecuteBatchAsync(LibraryDatabaseSchema.CreateMetadataAndMainSchemaStatements(), transactional: true, ct)
                    .ConfigureAwait(false);
                if (meta.GetValueOrDefault(LibraryDatabaseSchema.KnownCardKeysBackfillKey) != "1")
                    await BackfillKnownCardKeysAsync(ct).ConfigureAwait(false);
                sw.Stop();
                OpenDurationMs = sw.ElapsedMilliseconds;
                MigrationCountsSummary = meta.GetValueOrDefault(LibraryDatabaseSchema.MigrationCountsKey);
                var counts = await ReadCountsSummaryAsync(ct).ConfigureAwait(false);
                RecordDiagnostic($"Library store ready | open {OpenDurationMs}ms | {counts}");
                SetState(LibraryStoreState.Ready);
                return;
            }

            var hasLegacy = await HasAnyLegacySourceAsync(ct).ConfigureAwait(false);
            if (!hasLegacy && migrationState is null or LibraryDatabaseSchema.StateNone)
            {
                var init = new List<SqliteStatement>(LibraryDatabaseSchema.CreateMetadataAndMainSchemaStatements())
                {
                    new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                        [SqliteParam.Text("@k", LibraryDatabaseSchema.SchemaVersionKey), SqliteParam.Text("@v", LibraryDatabaseSchema.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture))]),
                    new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                        [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationStateKey), SqliteParam.Text("@v", LibraryDatabaseSchema.StateReady)]),
                    new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                        [SqliteParam.Text("@k", LibraryDatabaseSchema.LibraryRevisionKey), SqliteParam.Text("@v", "0")]),
                    new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                        [SqliteParam.Text("@k", LibraryDatabaseSchema.SyncConfirmedRevKey), SqliteParam.Text("@v", "0")]),
                    new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, '1');",
                        [SqliteParam.Text("@k", LibraryDatabaseSchema.KnownCardKeysBackfillKey)]),
                };
                await _conn.ExecuteBatchAsync(init, transactional: true, ct).ConfigureAwait(false);
                sw.Stop();
                OpenDurationMs = sw.ElapsedMilliseconds;
                RecordDiagnostic($"Library store ready (fresh) | open {OpenDurationMs}ms");
                SetState(LibraryStoreState.Ready);
                return;
            }

            SetState(LibraryStoreState.Migrating);
            RecordDiagnostic("Library migration started");
            var summary = await LibraryMigration.MigrateAsync(_conn, _jsonSource, ct).ConfigureAwait(false);
            preservingReadyDatabase = true;
            await BackfillCardGuidsAsync(ct).ConfigureAwait(false);
            await BackfillKnownCardKeysAsync(ct).ConfigureAwait(false);
            MigrationDurationMs = summary.DurationMs;
            sw.Stop();
            OpenDurationMs = sw.ElapsedMilliseconds;
            MigrationCountsSummary = $"cards={summary.Cards};dicts={summary.Dictionaries};keys={summary.Keys};folders={summary.Folders};known={summary.KnownCards}";
            RecordDiagnostic($"Library migration ready | total {OpenDurationMs}ms | migrate {MigrationDurationMs}ms | {MigrationCountsSummary}");
            SetState(LibraryStoreState.Ready);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LibraryDatabaseException ex)
        {
            RecordDiagnostic($"Library store error | stage={_state} code={ex.ErrorCode} sqlite={ex.SqliteErrorCode?.ToString(CultureInfo.InvariantCulture) ?? "none"}");
            if (!preservingReadyDatabase) await TryRecordMigrationErrorAsync(ex.ErrorCode.ToString()).ConfigureAwait(false);
            SetState(LibraryStoreState.Error, ex.ErrorCode, ex.Message);
        }
        catch (Exception ex)
        {
            RecordDiagnostic($"Library store error | stage={_state} type={ex.GetType().Name} hr=0x{ex.HResult:X8}");
            if (!preservingReadyDatabase) await TryRecordMigrationErrorAsync(ex.GetType().Name).ConfigureAwait(false);
            SetState(LibraryStoreState.Error, LibraryDatabaseErrorCode.DatabaseError, ex.Message);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task RetryAsync(CancellationToken ct = default)
    {
        if (_state == LibraryStoreState.Ready) return;
        await OpenAndMigrateAsync(ct).ConfigureAwait(false);
    }

    public async Task WaitUntilReadyAsync(CancellationToken ct = default)
    {
        if (_state == LibraryStoreState.Ready) return;
        if (_state == LibraryStoreState.Opening && _lifecycleGate.CurrentCount > 0)
            await OpenAndMigrateAsync(ct).ConfigureAwait(false);
        await _readyTcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    public void EnsureReadySync()
    {
        if (_state == LibraryStoreState.Ready) return;
        OpenAndMigrateAsync().GetAwaiter().GetResult();
    }

    public Task SetLocaleAsync(string locale, CancellationToken ct = default) =>
        _state == LibraryStoreState.Ready ? _conn.SetLocaleAsync(locale, ct) : Task.CompletedTask;

    private async Task<bool> HasAnyLegacySourceAsync(CancellationToken ct)
    {
        foreach (var key in new[] { "cards", "cardFolders", "dictionaries", "dictionaryFolders", KnownCardKeys.Id })
        {
            await using var stream = await _jsonSource.OpenJsonAsync(key, ct).ConfigureAwait(false);
            if (stream is not null) return true;
        }
        return false;
    }

    private async Task<bool> HasColumnAsync(string table, string column, CancellationToken ct)
    {
        var rows = await _conn.QueryAsync($"PRAGMA table_info({table});", ct: ct).ConfigureAwait(false);
        return rows.Any(r => string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(int NextPosition, long NextAddedAt)> NextPositionAndAddedAtAsync(string table, CancellationToken ct)
    {
        var rows = await _conn.QueryAsync(
            $"SELECT COALESCE(MAX(position), 0), COALESCE(MAX(added_at), 0) FROM {table};",
            ct: ct).ConfigureAwait(false);
        var nextPos = rows[0].GetInt32(0) + 1;
        var nextAddedAt = Math.Max(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rows[0].GetInt64(1) + 1);
        return (nextPos, nextAddedAt);
    }

    private async Task<Dictionary<string, string>> ReadMetadataAsync(CancellationToken ct)
    {
        var rows = await _conn.QueryAsync("SELECT key, value FROM library_metadata;", ct: ct).ConfigureAwait(false);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var row in rows)
            map[row.GetString(0)] = row.GetString(1);
        return map;
    }

    private async Task<string> ReadCountsSummaryAsync(CancellationToken ct)
    {
        var rows = await _conn.QueryAsync(
            """
            SELECT
                (SELECT COUNT(*) FROM cards),
                (SELECT COUNT(*) FROM dictionaries),
                (SELECT COALESCE(SUM(key_count), 0) FROM dictionaries),
                (SELECT COUNT(*) FROM library_folders),
                (SELECT COUNT(*) FROM known_cards);
            """, ct: ct).ConfigureAwait(false);
        var r = rows[0];
        return $"cards={r.GetInt32(0)};dicts={r.GetInt32(1)};keys={r.GetInt32(2)};folders={r.GetInt32(3)};known={r.GetInt32(4)}";
    }

    private async Task TryRecordMigrationErrorAsync(string errorTag)
    {
        try
        {
            await _conn.ExecuteBatchAsync(
            [
                new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationStateKey), SqliteParam.Text("@v", LibraryDatabaseSchema.StateError)]),
                new("INSERT OR REPLACE INTO library_metadata (key, value) VALUES (@k, @v);",
                    [SqliteParam.Text("@k", LibraryDatabaseSchema.MigrationErrorKey), SqliteParam.Text("@v", errorTag)]),
            ], transactional: true).ConfigureAwait(false);
        }
        catch { /* best effort */ }
    }

    // ---- Shared revision journal helpers (called under _writeGate) --------

    private static void AppendRevisionBump(List<SqliteStatement> statements, int section, string entityId, int changeKind, int source, string? detail = null)
    {
        statements.Add(new(
            """
            INSERT INTO library_changes (section, entity_id, change_kind, source, detail)
            VALUES (@sec, @id, @kind, @src, @detail);
            """,
            [
                SqliteParam.Int("@sec", section),
                SqliteParam.Text("@id", entityId),
                SqliteParam.Int("@kind", changeKind),
                SqliteParam.Int("@src", source),
                SqliteParam.Text("@detail", detail),
            ]));
        statements.Add(new(
            """
            INSERT INTO library_metadata (key, value)
            VALUES (@k, COALESCE((SELECT CAST(CAST(value AS INTEGER) + 1 AS TEXT) FROM library_metadata WHERE key = @k), '1'))
            ON CONFLICT(key) DO UPDATE SET value = CAST(CAST(library_metadata.value AS INTEGER) + 1 AS TEXT);
            """,
            [SqliteParam.Text("@k", LibraryDatabaseSchema.LibraryRevisionKey)]));
    }

    // ---- Folders (section 0 = cards, 1 = dictionaries) -------------------

    public async Task<IReadOnlyList<string>> GetFoldersAsync(int section, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var rows = await _conn.QueryAsync(
            "SELECT path FROM library_folders WHERE section = @sec;",
            [SqliteParam.Int("@sec", section)], ct).ConfigureAwait(false);
        var list = rows.Select(r => r.GetString(0)).ToList();
        list.Sort(FolderPath.TreeOrder);
        return list;
    }

    public async Task<IReadOnlyDictionary<string, int>> GetFolderCountsAsync(int section, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var table = section == 0 ? "cards" : "dictionaries";
        var rows = await _conn.QueryAsync(
            $"SELECT folder_path, COUNT(*) FROM {table} WHERE folder_path <> '' GROUP BY folder_path;",
            ct: ct).ConfigureAwait(false);
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in rows)
            result[row.GetString(0)] = row.GetInt32(1);
        return result;
    }

    public async Task<string?> FindFolderAsync(int section, string? path, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var norm = FolderPath.Normalize(path);
        if (norm.Length == 0) return null;
        var rows = await _conn.QueryAsync(
            "SELECT path FROM library_folders WHERE section = @sec AND path_fold = @fold;",
            [SqliteParam.Int("@sec", section), SqliteParam.Text("@fold", LibraryHelpers.FoldForSearch(norm))], ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0].GetString(0) : null;
    }

    public async Task<string?> AddFolderAsync(int section, string path, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        var norm = FolderPath.Normalize(path);
        if (norm.Length == 0) return null;

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        string? added;
        try
        {
            var existing = await FindFolderInternalAsync(section, norm, ct).ConfigureAwait(false);
            if (existing is not null) return null;
            var statements = new List<SqliteStatement>();
            added = await EnsureFolderStatementsAsync(section, norm, statements, new Dictionary<string, string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
            if (statements.Count > 0)
            {
                AppendRevisionBump(statements, section == 0 ? 2 : 3, added, changeKind: 0, source: 0);
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
            }
        }
        finally { _writeGate.Release(); }

        if (added is not null) RaiseSectionChanged(section);
        return added;
    }

    public async Task AddFoldersAsync(int section, IEnumerable<string> folders, CancellationToken ct = default)
    {
        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var statements = new List<SqliteStatement>();
            var pendingPaths = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var raw in folders)
            {
                var norm = FolderPath.Normalize(raw);
                if (norm.Length == 0) continue;
                var before = statements.Count;
                var path = await EnsureFolderStatementsAsync(section, norm, statements, pendingPaths, ct).ConfigureAwait(false);
                if (statements.Count > before)
                {
                    changed = true;
                    AppendRevisionBump(statements, section == 0 ? 2 : 3, path, changeKind: 0, source: 0);
                }
            }
            if (statements.Count > 0)
                await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        if (changed) RaiseSectionChanged(section);
    }

    public async Task<string?> RenameFolderAsync(int section, string path, string newName, CancellationToken ct = default)
    {
        var name = FolderPath.NormalizeName(newName);
        if (name.Length == 0) return null;
        var norm = FolderPath.Normalize(path);
        if (norm.Length == 0) return null;

        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        string? oldPath;
        string? newPath;
        try
        {
            oldPath = await FindFolderInternalAsync(section, norm, ct).ConfigureAwait(false);
            if (oldPath is null) return null;
            newPath = FolderPath.Combine(FolderPath.Parent(oldPath), name);
            if (newPath == oldPath) return oldPath;
            var taken = await FindFolderInternalAsync(section, newPath, ct).ConfigureAwait(false);
            if (taken is not null && !string.Equals(LibraryHelpers.FoldForSearch(taken), LibraryHelpers.FoldForSearch(oldPath), StringComparison.Ordinal))
                return null;

            await RelocateFolderInternalAsync(section, oldPath, newPath, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        RaiseFolderRelocated(section, oldPath, newPath);
        RaiseSectionChanged(section);
        return newPath;
    }

    public async Task<string?> MoveFolderAsync(int section, string path, string parent, CancellationToken ct = default)
    {
        var norm = FolderPath.Normalize(path);
        if (norm.Length == 0) return null;

        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        string? oldPath;
        string? newPath;
        try
        {
            oldPath = await FindFolderInternalAsync(section, norm, ct).ConfigureAwait(false);
            if (oldPath is null) return null;
            var normParent = FolderPath.Normalize(parent);
            var into = normParent.Length == 0 ? string.Empty : await FindFolderInternalAsync(section, normParent, ct).ConfigureAwait(false);
            if (into is null || (into.Length > 0 && FolderPath.IsWithin(into, oldPath))) return null;

            newPath = FolderPath.Combine(into, FolderPath.Name(oldPath));
            if (newPath == oldPath) return oldPath;
            var taken = await FindFolderInternalAsync(section, newPath, ct).ConfigureAwait(false);
            if (taken is not null && !string.Equals(LibraryHelpers.FoldForSearch(taken), LibraryHelpers.FoldForSearch(oldPath), StringComparison.Ordinal))
                return null;

            await RelocateFolderInternalAsync(section, oldPath, newPath, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        RaiseFolderRelocated(section, oldPath, newPath);
        RaiseSectionChanged(section);
        return newPath;
    }

    public async Task<bool> RemoveFolderAsync(int section, string path, CancellationToken ct = default)
    {
        var norm = FolderPath.Normalize(path);
        if (norm.Length == 0) return false;

        await WaitUntilReadyAsync(ct).ConfigureAwait(false);
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var oldPath = await FindFolderInternalAsync(section, norm, ct).ConfigureAwait(false);
            if (oldPath is null) return false;

            var parentPath = FolderPath.Parent(oldPath);
            long? parentId = null;
            if (parentPath.Length > 0)
            {
                var pRows = await _conn.QueryAsync(
                    "SELECT id FROM library_folders WHERE section = @sec AND path_fold = @fold;",
                    [SqliteParam.Int("@sec", section), SqliteParam.Text("@fold", LibraryHelpers.FoldForSearch(parentPath))], ct).ConfigureAwait(false);
                if (pRows.Count > 0) parentId = pRows[0].GetInt64(0);
            }

            var oldFold = LibraryHelpers.FoldForSearch(oldPath);
            var likePrefix = LibraryHelpers.EscapeLike(oldFold) + "/%";
            var folderRows = await _conn.QueryAsync(
                "SELECT id, path FROM library_folders WHERE section = @sec AND (path_fold = @exact OR path_fold LIKE @prefix ESCAPE '\\');",
                [SqliteParam.Int("@sec", section), SqliteParam.Text("@exact", oldFold), SqliteParam.Text("@prefix", likePrefix)], ct).ConfigureAwait(false);

            var folderIds = folderRows.Select(r => r.GetInt64(0)).ToList();
            var statements = new List<SqliteStatement>();
            var itemTable = section == 0 ? "cards" : "dictionaries";
            foreach (var fid in folderIds)
            {
                statements.Add(new(
                    $"UPDATE {itemTable} SET folder_id = @pid, folder_path = @ppath WHERE folder_id = @fid;",
                    [SqliteParam.Int("@pid", parentId), SqliteParam.Text("@ppath", parentPath), SqliteParam.Int("@fid", fid)]));
            }

            // Update item payload JSON for affected cards/dictionaries so payload_json stays aligned with folder_path.
            var affectedItems = await _conn.QueryAsync(
                $"SELECT id FROM {itemTable} WHERE folder_path = @exact OR LOWER(folder_path) LIKE @prefix ESCAPE '\\';",
                [SqliteParam.Text("@exact", oldPath), SqliteParam.Text("@prefix", likePrefix)], ct).ConfigureAwait(false);
            if (section == 0 && affectedItems.Count > 0)
            {
                foreach (var itemRow in affectedItems)
                {
                    var cardId = itemRow.GetString(0);
                    var pRows = await _conn.QueryAsync("SELECT payload_json FROM card_payloads WHERE card_id = @id;",
                        [SqliteParam.Text("@id", cardId)], ct).ConfigureAwait(false);
                    if (pRows.Count == 1)
                    {
                        var card = CardSave.FromJson(pRows[0].GetString(0));
                        card.Folder = parentPath;
                        statements.Add(new("UPDATE card_payloads SET payload_json = @json WHERE card_id = @id;",
                            [SqliteParam.Text("@id", cardId), SqliteParam.Text("@json", card.ToJson().ToJsonString())]));
                    }
                    AppendRevisionBump(statements, 0, cardId, changeKind: 0, source: 0);
                }
            }
            else if (section == 1)
            {
                foreach (var itemRow in affectedItems)
                    AppendRevisionBump(statements, 1, itemRow.GetString(0), changeKind: 0, source: 0);
            }

            // Delete target folder (ON DELETE CASCADE removes child folders).
            statements.Add(new("DELETE FROM library_folders WHERE section = @sec AND path_fold = @exact;",
                [SqliteParam.Int("@sec", section), SqliteParam.Text("@exact", oldFold)]));
            foreach (var fr in folderRows)
                AppendRevisionBump(statements, section == 0 ? 2 : 3, fr.GetString(1), changeKind: 1, source: 0);

            await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
        }
        finally { _writeGate.Release(); }

        RaiseSectionChanged(section);
        return true;
    }

    private async Task<string?> FindFolderInternalAsync(int section, string normalizedPath, CancellationToken ct)
    {
        var rows = await _conn.QueryAsync(
            "SELECT path FROM library_folders WHERE section = @sec AND path_fold = @fold;",
            [SqliteParam.Int("@sec", section), SqliteParam.Text("@fold", LibraryHelpers.FoldForSearch(normalizedPath))], ct).ConfigureAwait(false);
        return rows.Count > 0 ? rows[0].GetString(0) : null;
    }

    private async Task<string> EnsureFolderStatementsAsync(
        int section,
        string normalizedPath,
        List<SqliteStatement> statements,
        Dictionary<string, string> pendingPaths,
        CancellationToken ct)
    {
        var at = string.Empty;
        foreach (var segment in normalizedPath.Split(FolderPath.Separator, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = FolderPath.Combine(at, segment);
            var fold = LibraryHelpers.FoldForSearch(next);
            if (pendingPaths.TryGetValue(fold, out var pendingCanonical))
            {
                at = pendingCanonical;
                continue;
            }
            var existing = await FindFolderInternalAsync(section, next, ct).ConfigureAwait(false);
            if (existing is not null)
            {
                pendingPaths[fold] = existing;
                at = existing;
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
        return at;
    }

    private async Task RelocateFolderInternalAsync(int section, string oldPath, string newPath, CancellationToken ct)
    {
        var oldFold = LibraryHelpers.FoldForSearch(oldPath);
        var likePrefix = LibraryHelpers.EscapeLike(oldFold) + "/%";
        var folderRows = await _conn.QueryAsync(
            "SELECT id, path FROM library_folders WHERE section = @sec AND (path_fold = @exact OR path_fold LIKE @prefix ESCAPE '\\');",
            [SqliteParam.Int("@sec", section), SqliteParam.Text("@exact", oldFold), SqliteParam.Text("@prefix", likePrefix)], ct).ConfigureAwait(false);

        var statements = new List<SqliteStatement>();
        var newParentPath = FolderPath.Parent(newPath);
        var newParentFold = LibraryHelpers.FoldForSearch(newParentPath);

        foreach (var row in folderRows)
        {
            var id = row.GetInt64(0);
            var curPath = row.GetString(1);
            var rebased = FolderPath.Rebase(curPath, oldPath, newPath);
            var rebasedName = FolderPath.Name(rebased);
            var rebasedFold = LibraryHelpers.FoldForSearch(rebased);
            var rebasedNameFold = LibraryHelpers.FoldForSearch(rebasedName);

            if (curPath == oldPath)
            {
                statements.Add(new(
                    """
                    UPDATE library_folders
                    SET parent_id = CASE WHEN @pfold = '' THEN NULL ELSE (SELECT id FROM library_folders WHERE section = @sec AND path_fold = @pfold) END,
                        name = @name, name_fold = @name_fold, path = @path, path_fold = @path_fold
                    WHERE id = @id;
                    """,
                    [
                        SqliteParam.Int("@sec", section),
                        SqliteParam.Text("@pfold", newParentFold),
                        SqliteParam.Text("@name", rebasedName),
                        SqliteParam.Text("@name_fold", rebasedNameFold),
                        SqliteParam.Text("@path", rebased),
                        SqliteParam.Text("@path_fold", rebasedFold),
                        SqliteParam.Int("@id", id),
                    ]));
            }
            else
            {
                statements.Add(new(
                    "UPDATE library_folders SET name = @name, name_fold = @name_fold, path = @path, path_fold = @path_fold WHERE id = @id;",
                    [
                        SqliteParam.Text("@name", rebasedName),
                        SqliteParam.Text("@name_fold", rebasedNameFold),
                        SqliteParam.Text("@path", rebased),
                        SqliteParam.Text("@path_fold", rebasedFold),
                        SqliteParam.Int("@id", id),
                    ]));
            }

            var itemTable = section == 0 ? "cards" : "dictionaries";
            statements.Add(new(
                $"UPDATE {itemTable} SET folder_path = @path WHERE folder_id = @fid;",
                [SqliteParam.Text("@path", rebased), SqliteParam.Int("@fid", id)]));

            if (section == 0)
            {
                var cardRows = await _conn.QueryAsync("SELECT id FROM cards WHERE folder_id = @fid;",
                    [SqliteParam.Int("@fid", id)], ct).ConfigureAwait(false);
                foreach (var cr in cardRows)
                {
                    var cardId = cr.GetString(0);
                    var pRows = await _conn.QueryAsync("SELECT payload_json FROM card_payloads WHERE card_id = @id;",
                        [SqliteParam.Text("@id", cardId)], ct).ConfigureAwait(false);
                    if (pRows.Count == 1)
                    {
                        var card = CardSave.FromJson(pRows[0].GetString(0));
                        card.Folder = rebased;
                        statements.Add(new("UPDATE card_payloads SET payload_json = @json WHERE card_id = @id;",
                            [SqliteParam.Text("@id", cardId), SqliteParam.Text("@json", card.ToJson().ToJsonString())]));
                    }
                    AppendRevisionBump(statements, 0, cardId, changeKind: 0, source: 0);
                }
            }
            else
            {
                var dictRows = await _conn.QueryAsync("SELECT id FROM dictionaries WHERE folder_id = @fid;",
                    [SqliteParam.Int("@fid", id)], ct).ConfigureAwait(false);
                foreach (var dr in dictRows)
                    AppendRevisionBump(statements, 1, dr.GetString(0), changeKind: 0, source: 0);
            }
        }

        AppendRevisionBump(statements, section == 0 ? 2 : 3, newPath, changeKind: 0, source: 0, detail: oldPath);
        await _conn.ExecuteBatchAsync(statements, transactional: true, ct).ConfigureAwait(false);
    }

    private void RaiseSectionChanged(int section)
    {
        if (section == 0) CardsChanged?.Invoke();
        else DictionariesChanged?.Invoke();
    }

    private void RaiseFolderRelocated(int section, string oldPath, string newPath)
    {
        if (section == 0) CardFolderRelocated?.Invoke(oldPath, newPath);
        else DictionaryFolderRelocated?.Invoke(oldPath, newPath);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await _conn.DisposeAsync().ConfigureAwait(false);
        _lifecycleGate.Dispose();
        _writeGate.Dispose();
    }
}
