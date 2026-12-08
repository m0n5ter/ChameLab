using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Services;
using ChameLab.Services.Sqlite;
using Microsoft.Data.Sqlite;

namespace ChameLab.Sqlite;

public static class NativeSqliteRegistration
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 0)
            SQLitePCL.Batteries_V2.Init();
        AppServices.SqliteFactory = new NativeSqliteConnectionFactory();
    }
}

public sealed class NativeSqliteConnectionFactory : ISqliteConnectionFactory
{
    private static readonly ConditionalWeakTable<IKeyValueStore, InMemoryDatabaseState> MemoryStores = new();

    public ISqliteConnection Create(IKeyValueStore store, string databaseName = "library.sqlite3")
    {
        if (store is FileKeyValueStore fileStore)
        {
            Directory.CreateDirectory(fileStore.RootDirectory);
            var dbPath = Path.Combine(fileStore.RootDirectory, databaseName);
            return new NativeSqliteConnection(dbPath, isInMemory: false, anchorKeepAlive: null);
        }

        var mem = MemoryStores.GetValue(store, _ => new InMemoryDatabaseState(databaseName));
        return new NativeSqliteConnection(mem.DataSource, isInMemory: true, anchorKeepAlive: mem);
    }

    private sealed class InMemoryDatabaseState
    {
        public string DataSource { get; }
        public SqliteConnection Anchor { get; }

        public InMemoryDatabaseState(string databaseName)
        {
            var id = Guid.NewGuid().ToString("N");
            DataSource = $"file:chamelab_{databaseName}_{id}?mode=memory&cache=shared";
            Anchor = new SqliteConnection($"Data Source={DataSource}");
            Anchor.Open();
        }
    }
}

/// <summary>
/// Thread-safe, serial-executor-backed <see cref="ISqliteConnection"/> using <c>Microsoft.Data.Sqlite</c>.
/// All SQLite calls execute on a dedicated background worker thread to guarantee thread affinity,
/// WAL concurrency across Desktop/CLI, and non-blocking UI behavior.
/// </summary>
public sealed class NativeSqliteConnection : ISqliteConnection
{
    private readonly string _dataSource;
    private readonly object? _anchorKeepAlive;
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _worker;
    private SqliteConnection? _connection;
    private volatile bool _disposed;

    public NativeSqliteConnection(string dataSource, bool isInMemory, object? anchorKeepAlive)
    {
        _dataSource = dataSource;
        IsInMemory = isInMemory;
        _anchorKeepAlive = anchorKeepAlive;
        _worker = new Thread(RunLoop)
        {
            IsBackground = true,
            Name = "ChameLab.Sqlite",
        };
        _worker.Start();
    }

    public bool IsInMemory { get; }

    private void RunLoop()
    {
        try
        {
            foreach (var action in _queue.GetConsumingEnumerable())
            {
                try { action(); }
                catch { /* individual tasks observe their own exceptions */ }
            }
        }
        finally
        {
            _connection?.Dispose();
            _connection = null;
        }
    }

    private Task<T> RunOnWorkerAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct, bool allowBeforeOpen = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (ct.IsCancellationRequested) return Task.FromCanceled<T>(ct);

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _queue.Add(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }
                try
                {
                    if (!allowBeforeOpen && _connection is null)
                        throw new InvalidOperationException("SQLite connection is not open.");
                    var result = work(_connection!);
                    tcs.TrySetResult(result);
                }
                catch (SqliteException ex)
                {
                    tcs.TrySetException(TranslateException(ex));
                }
                catch (OperationCanceledException oce)
                {
                    tcs.TrySetCanceled(oce.CancellationToken);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }, ct);
        }
        catch (OperationCanceledException oce)
        {
            tcs.TrySetCanceled(oce.CancellationToken);
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetException(new ObjectDisposedException(nameof(NativeSqliteConnection)));
        }
        return tcs.Task;
    }

    public Task OpenAsync(string locale, CancellationToken ct = default) => RunOnWorkerAsync(_ =>
    {
        if (_connection is not null) return 0;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dataSource,
            Mode = IsInMemory ? SqliteOpenMode.Memory : SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ConnectionString);
        conn.Open();
        conn.CreateCollation("CHAMELAB_NAT", NaturalStringComparer.Instance.Compare);

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = IsInMemory
                ? "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;"
                : "PRAGMA journal_mode = WAL; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY;";
            pragma.ExecuteNonQuery();
        }

        _connection = conn;
        return 0;
    }, ct, allowBeforeOpen: true);

    public Task SetLocaleAsync(string locale, CancellationToken ct = default) => RunOnWorkerAsync(conn =>
    {
        conn.CreateCollation("CHAMELAB_NAT", NaturalStringComparer.Instance.Compare);
        return 0;
    }, ct);

    public Task<IReadOnlyList<SqliteRow>> QueryAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
        => RunOnWorkerAsync<IReadOnlyList<SqliteRow>>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            BindParameters(cmd, parameters);
            using var reader = cmd.ExecuteReader();
            var rows = new List<SqliteRow>();
            var fieldCount = reader.FieldCount;
            while (reader.Read())
            {
                var values = new SqliteValue[fieldCount];
                for (var i = 0; i < fieldCount; i++)
                    values[i] = ReadValue(reader, i);
                rows.Add(new SqliteRow(values));
            }
            return rows;
        }, ct);

    public Task<int> ExecuteAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
        => RunOnWorkerAsync(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            BindParameters(cmd, parameters);
            return cmd.ExecuteNonQuery();
        }, ct);

    public Task ExecuteBatchAsync(IReadOnlyList<SqliteStatement> statements, bool transactional = true, CancellationToken ct = default)
        => RunOnWorkerAsync(conn =>
        {
            if (statements.Count == 0) return 0;
            SqliteTransaction? tx = null;
            if (transactional) tx = conn.BeginTransaction(IsolationLevel.Serializable);
            try
            {
                foreach (var stmt in statements)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = stmt.Sql;
                    BindParameters(cmd, stmt.Parameters);
                    cmd.ExecuteNonQuery();
                }
                tx?.Commit();
                return 0;
            }
            catch
            {
                try { tx?.Rollback(); } catch { }
                throw;
            }
            finally
            {
                tx?.Dispose();
            }
        }, ct);

    public Task BulkInsertCardsAsync(string cardsTable, string payloadsTable, IReadOnlyList<CardBulkInsertRow> rows, CancellationToken ct = default)
        => RunOnWorkerAsync(conn =>
        {
            if (rows.Count == 0) return 0;
            using var tx = conn.BeginTransaction();
            using var cardCmd = conn.CreateCommand();
            cardCmd.Transaction = tx;
            cardCmd.CommandText = $"""
                INSERT INTO {cardsTable}
                    (id, folder_id, folder_path, position, name, name_fold, color, uid, uid_hex, tag, slot_tag, sense, has_data, content_hash, identity_keys_hash, added_at)
                VALUES
                    (@id, @folder_id, @folder_path, @position, @name, @name_fold, @color, @uid, @uid_hex, @tag, @slot_tag, @sense, @has_data, @content_hash, @identity_keys_hash, @added_at);
                """;
            var pId = cardCmd.Parameters.Add("@id", SqliteType.Text);
            var pFolderId = cardCmd.Parameters.Add("@folder_id", SqliteType.Integer);
            var pFolderPath = cardCmd.Parameters.Add("@folder_path", SqliteType.Text);
            var pPos = cardCmd.Parameters.Add("@position", SqliteType.Integer);
            var pName = cardCmd.Parameters.Add("@name", SqliteType.Text);
            var pNameFold = cardCmd.Parameters.Add("@name_fold", SqliteType.Text);
            var pColor = cardCmd.Parameters.Add("@color", SqliteType.Text);
            var pUid = cardCmd.Parameters.Add("@uid", SqliteType.Blob);
            var pUidHex = cardCmd.Parameters.Add("@uid_hex", SqliteType.Text);
            var pTag = cardCmd.Parameters.Add("@tag", SqliteType.Integer);
            var pSlotTag = cardCmd.Parameters.Add("@slot_tag", SqliteType.Integer);
            var pSense = cardCmd.Parameters.Add("@sense", SqliteType.Integer);
            var pHasData = cardCmd.Parameters.Add("@has_data", SqliteType.Integer);
            var pHash = cardCmd.Parameters.Add("@content_hash", SqliteType.Text);
            var pKeysHash = cardCmd.Parameters.Add("@identity_keys_hash", SqliteType.Text);
            var pAddedAt = cardCmd.Parameters.Add("@added_at", SqliteType.Integer);
            cardCmd.Prepare();

            using var payloadCmd = conn.CreateCommand();
            payloadCmd.Transaction = tx;
            payloadCmd.CommandText = $"INSERT INTO {payloadsTable} (card_id, payload_json) VALUES (@card_id, @payload_json);";
            var ppId = payloadCmd.Parameters.Add("@card_id", SqliteType.Text);
            var ppJson = payloadCmd.Parameters.Add("@payload_json", SqliteType.Text);
            payloadCmd.Prepare();

            foreach (var row in rows)
            {
                pId.Value = row.Id;
                pFolderId.Value = row.FolderId is { } fid ? fid : DBNull.Value;
                pFolderPath.Value = row.FolderPath;
                pPos.Value = row.Position;
                pName.Value = row.Name;
                pNameFold.Value = row.NameFold;
                pColor.Value = row.Color;
                pUid.Value = row.Uid;
                pUidHex.Value = row.UidHex;
                pTag.Value = row.Tag;
                pSlotTag.Value = row.SlotTag;
                pSense.Value = row.Sense;
                pHasData.Value = row.HasData;
                pHash.Value = row.ContentHash;
                pKeysHash.Value = (object?)row.IdentityKeysHash ?? DBNull.Value;
                pAddedAt.Value = row.AddedAt;
                cardCmd.ExecuteNonQuery();

                ppId.Value = row.Id;
                ppJson.Value = row.PayloadJson;
                payloadCmd.ExecuteNonQuery();
            }

            tx.Commit();
            return 0;
        }, ct);

    public Task BulkInsertDictionaryKeysAsync(string keysTable, string dictionaryId, int startPosition, IReadOnlyList<byte[]> keys, CancellationToken ct = default)
        => RunOnWorkerAsync(conn =>
        {
            if (keys.Count == 0) return 0;
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"INSERT INTO {keysTable} (dictionary_id, position, key, key_length) VALUES (@dict_id, @pos, @key, @len);";
            var pDict = cmd.Parameters.Add("@dict_id", SqliteType.Text);
            var pPos = cmd.Parameters.Add("@pos", SqliteType.Integer);
            var pKey = cmd.Parameters.Add("@key", SqliteType.Blob);
            var pLen = cmd.Parameters.Add("@len", SqliteType.Integer);
            cmd.Prepare();

            pDict.Value = dictionaryId;
            for (var i = 0; i < keys.Count; i++)
            {
                var k = keys[i];
                pPos.Value = startPosition + i;
                pKey.Value = k;
                pLen.Value = k.Length;
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return 0;
        }, ct);

    private static void BindParameters(SqliteCommand cmd, IReadOnlyList<SqliteParam>? parameters)
    {
        if (parameters is null || parameters.Count == 0) return;
        foreach (var p in parameters)
        {
            var param = cmd.CreateParameter();
            param.ParameterName = p.Name;
            switch (p.Value.Kind)
            {
                case SqliteValueKind.Null:
                    param.Value = DBNull.Value;
                    break;
                case SqliteValueKind.Integer:
                    param.SqliteType = SqliteType.Integer;
                    param.Value = p.Value.IntValue;
                    break;
                case SqliteValueKind.Real:
                    param.SqliteType = SqliteType.Real;
                    param.Value = p.Value.RealValue;
                    break;
                case SqliteValueKind.Text:
                    param.SqliteType = SqliteType.Text;
                    param.Value = p.Value.TextValue ?? string.Empty;
                    break;
                case SqliteValueKind.Blob:
                    param.SqliteType = SqliteType.Blob;
                    param.Value = p.Value.BlobValue ?? Array.Empty<byte>();
                    break;
            }
            cmd.Parameters.Add(param);
        }
    }

    private static SqliteValue ReadValue(SqliteDataReader reader, int i)
    {
        if (reader.IsDBNull(i)) return SqliteValue.Null;
        return reader.GetFieldType(i) switch
        {
            var t when t == typeof(long) => SqliteValue.FromInt64(reader.GetInt64(i)),
            var t when t == typeof(double) => SqliteValue.FromReal(reader.GetDouble(i)),
            var t when t == typeof(string) => SqliteValue.FromText(reader.GetString(i)),
            var t when t == typeof(byte[]) => SqliteValue.FromBlob((byte[])reader.GetValue(i)),
            _ => SqliteValue.FromText(reader.GetValue(i)?.ToString()),
        };
    }

    private static LibraryDatabaseException TranslateException(SqliteException ex)
    {
        // SQLITE_FULL = 13, SQLITE_IOERR = 10, SQLITE_BUSY = 5, SQLITE_CORRUPT = 11, SQLITE_NOTADB = 26
        var code = ex.SqliteErrorCode switch
        {
            13 => LibraryDatabaseErrorCode.QuotaExceeded,
            11 or 26 => LibraryDatabaseErrorCode.CorruptSource,
            _ => LibraryDatabaseErrorCode.DatabaseError,
        };
        return new LibraryDatabaseException(code, ex.Message, ex.SqliteErrorCode, ex);
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed) return ValueTask.CompletedTask;
        _disposed = true;
        _queue.CompleteAdding();
        _worker.Join(TimeSpan.FromSeconds(5));
        _queue.Dispose();
        GC.KeepAlive(_anchorKeepAlive);
        return ValueTask.CompletedTask;
    }
}
