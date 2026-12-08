using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace ChameLab.Services.Sqlite;

public enum SqliteValueKind
{
    Null = 0,
    Integer = 1,
    Real = 2,
    Text = 3,
    Blob = 4,
}

public readonly struct SqliteValue
{
    private SqliteValue(SqliteValueKind kind, long intValue, double realValue, string? textValue, byte[]? blobValue)
    {
        Kind = kind;
        IntValue = intValue;
        RealValue = realValue;
        TextValue = textValue;
        BlobValue = blobValue;
    }

    public SqliteValueKind Kind { get; }
    public long IntValue { get; }
    public double RealValue { get; }
    public string? TextValue { get; }
    public byte[]? BlobValue { get; }

    public bool IsNull => Kind == SqliteValueKind.Null;

    public static SqliteValue Null => default;
    public static SqliteValue FromInt64(long value) => new(SqliteValueKind.Integer, value, 0, null, null);
    public static SqliteValue FromInt32(int value) => new(SqliteValueKind.Integer, value, 0, null, null);
    public static SqliteValue FromReal(double value) => new(SqliteValueKind.Real, 0, value, null, null);
    public static SqliteValue FromText(string? value) => value is null ? Null : new(SqliteValueKind.Text, 0, 0, value, null);
    public static SqliteValue FromBlob(byte[]? value) => value is null ? Null : new(SqliteValueKind.Blob, 0, 0, null, value);

    public long AsInt64() => Kind switch
    {
        SqliteValueKind.Integer => IntValue,
        SqliteValueKind.Real => (long)RealValue,
        SqliteValueKind.Text when long.TryParse(TextValue, out var v) => v,
        _ => throw new InvalidCastException($"Cannot convert {Kind} to Int64."),
    };

    public int AsInt32() => checked((int)AsInt64());

    public long? AsNullableInt64() => IsNull ? null : AsInt64();
    public int? AsNullableInt32() => IsNull ? null : AsInt32();

    public string AsString() => Kind switch
    {
        SqliteValueKind.Text => TextValue ?? string.Empty,
        SqliteValueKind.Integer => IntValue.ToString(),
        _ => throw new InvalidCastException($"Cannot convert {Kind} to String."),
    };

    public string? AsStringOrNull() => IsNull ? null : AsString();

    public byte[] AsBlob() => Kind switch
    {
        SqliteValueKind.Blob => BlobValue ?? Array.Empty<byte>(),
        _ => throw new InvalidCastException($"Cannot convert {Kind} to Blob."),
    };

    public byte[]? AsBlobOrNull() => IsNull ? null : AsBlob();
}

public sealed record SqliteParam(string Name, SqliteValue Value)
{
    public static SqliteParam Null(string name) => new(name, SqliteValue.Null);
    public static SqliteParam Int(string name, long value) => new(name, SqliteValue.FromInt64(value));
    public static SqliteParam Int(string name, long? value) => new(name, value is { } v ? SqliteValue.FromInt64(v) : SqliteValue.Null);
    public static SqliteParam Text(string name, string? value) => new(name, SqliteValue.FromText(value));
    public static SqliteParam Blob(string name, byte[]? value) => new(name, SqliteValue.FromBlob(value));
}

public sealed record SqliteStatement(string Sql, IReadOnlyList<SqliteParam>? Parameters = null);

public sealed class SqliteRow(SqliteValue[] values)
{
    public int ColumnCount => values.Length;
    public SqliteValue this[int index] => values[index];
    public bool IsNull(int index) => values[index].IsNull;
    public long GetInt64(int index) => values[index].AsInt64();
    public int GetInt32(int index) => values[index].AsInt32();
    public long? GetNullableInt64(int index) => values[index].AsNullableInt64();
    public int? GetNullableInt32(int index) => values[index].AsNullableInt32();
    public bool GetBoolean(int index) => values[index].AsInt64() != 0;
    public string GetString(int index) => values[index].AsString();
    public string? GetStringOrNull(int index) => values[index].AsStringOrNull();
    public byte[] GetBlob(int index) => values[index].AsBlob();
    public byte[]? GetBlobOrNull(int index) => values[index].AsBlobOrNull();
}

public sealed record CardBulkInsertRow(
    string Id,
    long? FolderId,
    string FolderPath,
    int Position,
    string Name,
    string NameFold,
    string Color,
    byte[] Uid,
    string UidHex,
    int Tag,
    int SlotTag,
    int Sense,
    int HasData,
    string ContentHash,
    string PayloadJson,
    string? IdentityKeysHash = null,
    long AddedAt = 0);

public enum LibraryDatabaseErrorCode
{
    None = 0,
    LockedByOtherTab = 1,
    StorageUnavailable = 2,
    QuotaExceeded = 3,
    CorruptSource = 4,
    DatabaseError = 5,
}

public sealed class LibraryDatabaseException : Exception
{
    public LibraryDatabaseException(
        LibraryDatabaseErrorCode errorCode,
        string message,
        int? sqliteErrorCode = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        SqliteErrorCode = sqliteErrorCode;
    }

    public LibraryDatabaseErrorCode ErrorCode { get; }
    public int? SqliteErrorCode { get; }
}

/// <summary>
/// Platform SQLite database backend (Microsoft.Data.Sqlite on native targets, OPFS Web Worker on Browser WASM).
/// </summary>
public interface ISqliteConnection : IAsyncDisposable
{
    bool IsInMemory { get; }
    Task OpenAsync(string locale, CancellationToken ct = default);
    Task SetLocaleAsync(string locale, CancellationToken ct = default);
    Task<IReadOnlyList<SqliteRow>> QueryAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default);
    Task<int> ExecuteAsync(string sql, IReadOnlyList<SqliteParam>? parameters = null, CancellationToken ct = default);
    Task ExecuteBatchAsync(IReadOnlyList<SqliteStatement> statements, bool transactional = true, CancellationToken ct = default);
    Task BulkInsertCardsAsync(string cardsTable, string payloadsTable, IReadOnlyList<CardBulkInsertRow> rows, CancellationToken ct = default);
    Task BulkInsertDictionaryKeysAsync(string keysTable, string dictionaryId, int startPosition, IReadOnlyList<byte[]> keys, CancellationToken ct = default);
}

public interface ISqliteConnectionFactory
{
    ISqliteConnection Create(IKeyValueStore store, string databaseName = "library.sqlite3");
}
