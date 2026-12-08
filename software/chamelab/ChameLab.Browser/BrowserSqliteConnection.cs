using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Services;
using ChameLab.Services.Sqlite;

namespace ChameLab.Browser;

[SupportedOSPlatform("browser")]
internal static partial class BrowserSqliteInterop
{
    private static Task? _import;

    public static async Task EnsureModuleAsync()
    {
        var page = JSHost.GlobalThis.GetPropertyAsJSObject("document")!.GetPropertyAsString("baseURI")!;
        try { await (_import ??= JSHost.ImportAsync("sqlite-bridge", new Uri(new Uri(page), "sqlite-bridge.js").AbsoluteUri)); }
        catch { _import = null; throw; }
    }

    [JSImport("createConnection", "sqlite-bridge")]
    public static partial int CreateConnection();

    [JSImport("open", "sqlite-bridge")]
    public static partial Task OpenAsync(int id, string dbName, string locale);

    [JSImport("setLocale", "sqlite-bridge")]
    public static partial Task SetLocaleAsync(int id, string locale);

    [JSImport("query", "sqlite-bridge")]
    public static partial Task<int> QueryAsync(int id, string sql, byte[] packedParams);

    [JSImport("takeQueryResult", "sqlite-bridge")]
    public static partial byte[] TakeQueryResult(int handle);

    [JSImport("execute", "sqlite-bridge")]
    public static partial Task<int> ExecuteAsync(int id, string sql, byte[] packedParams);

    [JSImport("executeBatch", "sqlite-bridge")]
    public static partial Task ExecuteBatchAsync(int id, string[] statements, byte[] packedParamsFlat, int[] paramOffsets, bool transactional);

    [JSImport("bulkInsertCards", "sqlite-bridge")]
    public static partial Task BulkInsertCardsAsync(int id, string cardsTable, string payloadsTable, byte[] packed);

    [JSImport("bulkInsertKeys", "sqlite-bridge")]
    public static partial Task BulkInsertKeysAsync(int id, string keysTable, string dictionaryId, int startPosition, byte[] packedKeys, byte[] lengths);

    [JSImport("close", "sqlite-bridge")]
    public static partial Task CloseAsync(int id);

    [JSImport("openLocalStorageStream", "sqlite-bridge")]
    public static partial int OpenLocalStorageStream(string key);

    [JSImport("readLocalStorageChunk", "sqlite-bridge")]
    public static partial byte[] ReadLocalStorageChunk(int handle, int maxBytes);

    [JSImport("closeLocalStorageStream", "sqlite-bridge")]
    public static partial void CloseLocalStorageStream(int handle);

    [JSImport("exportLegacyLocalStorageBackup", "sqlite-bridge")]
    public static partial byte[] ExportLegacyLocalStorageBackup();
}

[SupportedOSPlatform("browser")]
public static class BrowserSqliteRegistration
{
    public static void Register()
    {
        AppServices.SqliteFactory = new BrowserSqliteConnectionFactory();
        AppServices.StreamingJsonSource = new BrowserStreamingJsonSource();
    }

    public static byte[] ExportLegacyLocalStorageBackup() =>
        BrowserSqliteInterop.ExportLegacyLocalStorageBackup();
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserStreamingJsonSource : IStreamingJsonSource
{
    public async Task<IStreamingByteSource?> OpenJsonAsync(string key, CancellationToken ct = default)
    {
        await BrowserSqliteInterop.EnsureModuleAsync().ConfigureAwait(false);
        var handle = BrowserSqliteInterop.OpenLocalStorageStream(key);
        return handle <= 0 ? null : new LocalStorageChunkSource(handle);
    }

    private sealed class LocalStorageChunkSource(int handle) : IStreamingByteSource
    {
        private bool _closed;

        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_closed || buffer.Length == 0) return ValueTask.FromResult(0);
            var chunk = BrowserSqliteInterop.ReadLocalStorageChunk(handle, buffer.Length);
            if (chunk.Length == 0) return ValueTask.FromResult(0);
            chunk.AsSpan().CopyTo(buffer.Span);
            return ValueTask.FromResult(chunk.Length);
        }

        public ValueTask DisposeAsync()
        {
            if (!_closed)
            {
                _closed = true;
                BrowserSqliteInterop.CloseLocalStorageStream(handle);
            }
            return ValueTask.CompletedTask;
        }
    }
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserSqliteConnectionFactory : ISqliteConnectionFactory
{
    public ISqliteConnection Create(IKeyValueStore store, string databaseName = "library.sqlite3") =>
        new BrowserSqliteConnection(databaseName);
}

[SupportedOSPlatform("browser")]
internal sealed class BrowserSqliteConnection(string databaseName) : ISqliteConnection
{
    private int _connId;
    private bool _disposed;

    public bool IsInMemory => false;

    public async Task OpenAsync(string locale, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await BrowserSqliteInterop.EnsureModuleAsync().WaitAsync(ct).ConfigureAwait(false);
        if (_connId != 0)
        {
            await CloseWorkerAsync().ConfigureAwait(false);
        }
        _connId = BrowserSqliteInterop.CreateConnection();
        try
        {
            await BrowserSqliteInterop.OpenAsync(_connId, databaseName, locale).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await CloseWorkerAsync().ConfigureAwait(false);
            throw TranslateJsError(ex);
        }
    }

    public async Task SetLocaleAsync(string locale, CancellationToken ct = default)
    {
        if (_connId == 0) return;
        try { await BrowserSqliteInterop.SetLocaleAsync(_connId, locale).WaitAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    public async Task<IReadOnlyList<SqliteRow>> QueryAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
    {
        try
        {
            var packed = EncodeParams(parameters);
            var handle = await BrowserSqliteInterop.QueryAsync(_connId, sql, packed).WaitAsync(ct).ConfigureAwait(false);
            var raw = BrowserSqliteInterop.TakeQueryResult(handle);
            return DecodeRows(raw);
        }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    public async Task<int> ExecuteAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default)
    {
        try
        {
            var packed = EncodeParams(parameters);
            return await BrowserSqliteInterop.ExecuteAsync(_connId, sql, packed).WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    public async Task ExecuteBatchAsync(IReadOnlyList<SqliteStatement> statements, bool transactional = true, CancellationToken ct = default)
    {
        if (statements.Count == 0) return;
        try
        {
            var sqls = new string[statements.Count];
            var offsets = new int[statements.Count * 2];
            using var ms = new MemoryStream();
            for (var i = 0; i < statements.Count; i++)
            {
                sqls[i] = statements[i].Sql;
                var encoded = EncodeParams(statements[i].Parameters);
                offsets[i * 2] = (int)ms.Position;
                offsets[i * 2 + 1] = encoded.Length;
                if (encoded.Length > 0) ms.Write(encoded);
            }
            await BrowserSqliteInterop.ExecuteBatchAsync(_connId, sqls, ms.ToArray(), offsets, transactional)
                .WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    public async Task BulkInsertCardsAsync(string cardsTable, string payloadsTable, IReadOnlyList<CardBulkInsertRow> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return;
        try
        {
            using var ms = new MemoryStream();
            Span<byte> buf = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(buf, rows.Count);
            ms.Write(buf[..4]);

            static void WriteStr(MemoryStream s, string text, Span<byte> lenBuf)
            {
                var utf8 = Encoding.UTF8.GetBytes(text);
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, utf8.Length);
                s.Write(lenBuf[..4]);
                s.Write(utf8);
            }

            static void WriteBlob(MemoryStream s, byte[] bytes, Span<byte> lenBuf)
            {
                BinaryPrimitives.WriteInt32LittleEndian(lenBuf, bytes.Length);
                s.Write(lenBuf[..4]);
                s.Write(bytes);
            }

            foreach (var r in rows)
            {
                WriteStr(ms, r.Id, buf);
                if (r.FolderId is { } fid)
                {
                    ms.WriteByte(1);
                    BinaryPrimitives.WriteInt64LittleEndian(buf, fid);
                    ms.Write(buf);
                }
                else
                {
                    ms.WriteByte(0);
                }
                WriteStr(ms, r.FolderPath, buf);
                BinaryPrimitives.WriteInt32LittleEndian(buf, r.Position); ms.Write(buf[..4]);
                WriteStr(ms, r.Name, buf);
                WriteStr(ms, r.NameFold, buf);
                WriteStr(ms, r.Color, buf);
                WriteBlob(ms, r.Uid, buf);
                WriteStr(ms, r.UidHex, buf);
                BinaryPrimitives.WriteInt32LittleEndian(buf, r.Tag); ms.Write(buf[..4]);
                BinaryPrimitives.WriteInt32LittleEndian(buf, r.SlotTag); ms.Write(buf[..4]);
                BinaryPrimitives.WriteInt32LittleEndian(buf, r.Sense); ms.Write(buf[..4]);
                BinaryPrimitives.WriteInt32LittleEndian(buf, r.HasData); ms.Write(buf[..4]);
                WriteStr(ms, r.ContentHash, buf);
                WriteStr(ms, r.IdentityKeysHash ?? string.Empty, buf);
                BinaryPrimitives.WriteInt64LittleEndian(buf, r.AddedAt); ms.Write(buf);
                WriteStr(ms, r.PayloadJson, buf);
            }

            await BrowserSqliteInterop.BulkInsertCardsAsync(_connId, cardsTable, payloadsTable, ms.ToArray())
                .WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    public async Task BulkInsertDictionaryKeysAsync(string keysTable, string dictionaryId, int startPosition, IReadOnlyList<byte[]> keys, CancellationToken ct = default)
    {
        if (keys.Count == 0) return;
        try
        {
            var totalBytes = 0;
            var lengths = new byte[keys.Count];
            for (var i = 0; i < keys.Count; i++)
            {
                lengths[i] = (byte)keys[i].Length;
                totalBytes += keys[i].Length;
            }
            var packed = new byte[totalBytes];
            var offset = 0;
            foreach (var k in keys)
            {
                Buffer.BlockCopy(k, 0, packed, offset, k.Length);
                offset += k.Length;
            }
            await BrowserSqliteInterop.BulkInsertKeysAsync(_connId, keysTable, dictionaryId, startPosition, packed, lengths)
                .WaitAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) { throw TranslateJsError(ex); }
    }

    private static byte[] EncodeParams(IReadOnlyList<SqliteParam>? parameters)
    {
        if (parameters is null || parameters.Count == 0) return Array.Empty<byte>();
        using var ms = new MemoryStream();
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteInt32LittleEndian(buf, parameters.Count);
        ms.Write(buf[..4]);

        foreach (var p in parameters)
        {
            var nameBytes = Encoding.UTF8.GetBytes(p.Name);
            BinaryPrimitives.WriteInt32LittleEndian(buf, nameBytes.Length);
            ms.Write(buf[..4]);
            ms.Write(nameBytes);

            ms.WriteByte((byte)p.Value.Kind);
            switch (p.Value.Kind)
            {
                case SqliteValueKind.Null:
                    break;
                case SqliteValueKind.Integer:
                    BinaryPrimitives.WriteInt64LittleEndian(buf, p.Value.IntValue);
                    ms.Write(buf);
                    break;
                case SqliteValueKind.Real:
                    BinaryPrimitives.WriteDoubleLittleEndian(buf, p.Value.RealValue);
                    ms.Write(buf);
                    break;
                case SqliteValueKind.Text:
                    var textBytes = Encoding.UTF8.GetBytes(p.Value.TextValue ?? string.Empty);
                    BinaryPrimitives.WriteInt32LittleEndian(buf, textBytes.Length);
                    ms.Write(buf[..4]);
                    ms.Write(textBytes);
                    break;
                case SqliteValueKind.Blob:
                    var blob = p.Value.BlobValue ?? Array.Empty<byte>();
                    BinaryPrimitives.WriteInt32LittleEndian(buf, blob.Length);
                    ms.Write(buf[..4]);
                    ms.Write(blob);
                    break;
            }
        }
        return ms.ToArray();
    }

    private static IReadOnlyList<SqliteRow> DecodeRows(byte[] raw)
    {
        var span = raw.AsSpan();
        if (span.Length < 8) return Array.Empty<SqliteRow>();
        var rowCount = BinaryPrimitives.ReadInt32LittleEndian(span);
        var colCount = BinaryPrimitives.ReadInt32LittleEndian(span[4..]);
        var offset = 8;
        var rows = new SqliteRow[rowCount];

        for (var r = 0; r < rowCount; r++)
        {
            var values = new SqliteValue[colCount];
            for (var c = 0; c < colCount; c++)
            {
                var kind = (SqliteValueKind)span[offset++];
                switch (kind)
                {
                    case SqliteValueKind.Null:
                        values[c] = SqliteValue.Null;
                        break;
                    case SqliteValueKind.Integer:
                        values[c] = SqliteValue.FromInt64(BinaryPrimitives.ReadInt64LittleEndian(span[offset..]));
                        offset += 8;
                        break;
                    case SqliteValueKind.Real:
                        values[c] = SqliteValue.FromReal(BinaryPrimitives.ReadDoubleLittleEndian(span[offset..]));
                        offset += 8;
                        break;
                    case SqliteValueKind.Text:
                    {
                        var len = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
                        offset += 4;
                        values[c] = SqliteValue.FromText(Encoding.UTF8.GetString(span.Slice(offset, len)));
                        offset += len;
                        break;
                    }
                    case SqliteValueKind.Blob:
                    {
                        var len = BinaryPrimitives.ReadInt32LittleEndian(span[offset..]);
                        offset += 4;
                        values[c] = SqliteValue.FromBlob(span.Slice(offset, len).ToArray());
                        offset += len;
                        break;
                    }
                }
            }
            rows[r] = new SqliteRow(values);
        }
        return rows;
    }

    private static Exception TranslateJsError(Exception ex)
    {
        if (ex is LibraryDatabaseException or OperationCanceledException) return ex;
        var msg = ex.Message;
        var sep = msg.IndexOf('|');
        if (sep > 0)
        {
            var tag = msg[..sep];
            var detail = msg[(sep + 1)..];
            var code = tag switch
            {
                "LOCKED_BY_OTHER_TAB" => LibraryDatabaseErrorCode.LockedByOtherTab,
                "STORAGE_UNAVAILABLE" => LibraryDatabaseErrorCode.StorageUnavailable,
                "QUOTA_EXCEEDED" => LibraryDatabaseErrorCode.QuotaExceeded,
                "CORRUPT_DATABASE" => LibraryDatabaseErrorCode.CorruptSource,
                _ => LibraryDatabaseErrorCode.DatabaseError,
            };
            return new LibraryDatabaseException(code, detail, innerException: ex);
        }
        return new LibraryDatabaseException(LibraryDatabaseErrorCode.DatabaseError, msg, innerException: ex);
    }

    private async Task CloseWorkerAsync()
    {
        var id = Interlocked.Exchange(ref _connId, 0);
        if (id != 0)
        {
            try { await BrowserSqliteInterop.CloseAsync(id).ConfigureAwait(false); }
            catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await CloseWorkerAsync().ConfigureAwait(false);
    }
}
