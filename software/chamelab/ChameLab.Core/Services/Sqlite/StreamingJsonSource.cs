using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ChameLab.Services.Sqlite;

/// <summary>
/// Reads raw UTF-8 JSON bytes in chunks so large libraries migrate without allocating
/// a full managed string or full JSON DOM in memory (or in Browser WASM).
/// </summary>
public interface IStreamingByteSource : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default);
}

public interface IStreamingJsonSource
{
    Task<IStreamingByteSource?> OpenJsonAsync(string key, CancellationToken ct = default);
}

internal sealed class DefaultStreamingJsonSource(IKeyValueStore store) : IStreamingJsonSource
{
    public Task<IStreamingByteSource?> OpenJsonAsync(string key, CancellationToken ct = default)
    {
        if (store is FileKeyValueStore fileStore)
        {
            var path = Path.Combine(fileStore.RootDirectory, key + ".json");
            if (!File.Exists(path)) return Task.FromResult<IStreamingByteSource?>(null);
            Stream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
            return Task.FromResult<IStreamingByteSource?>(new StreamByteSource(stream));
        }

        var text = store.Read(key);
        if (text is null) return Task.FromResult<IStreamingByteSource?>(null);
        return Task.FromResult<IStreamingByteSource?>(new StreamByteSource(new MemoryStream(Encoding.UTF8.GetBytes(text))));
    }

    private sealed class StreamByteSource(Stream stream) : IStreamingByteSource
    {
        public ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            stream.ReadAsync(buffer, ct);

        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}

/// <summary>
/// Incremental <see cref="Utf8JsonReader"/> driver over an <see cref="IStreamingByteSource"/>.
/// Buffers only the currently unconsumed JSON tail (growing only when a single token exceeds the chunk size).
/// </summary>
internal sealed class AsyncJsonStreamReader(IStreamingByteSource source) : IAsyncDisposable
{
    private byte[] _buffer = new byte[65536];
    private int _offset;
    private int _length;
    private bool _eof;
    private bool _initialized;
    private JsonReaderState _state = new(new JsonReaderOptions
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 64,
    });

    public async ValueTask InitializeAsync(CancellationToken ct)
    {
        if (_initialized) return;
        _initialized = true;
        await RefillAsync(ct).ConfigureAwait(false);
        if (_length >= 3 && _buffer[0] == 0xEF && _buffer[1] == 0xBB && _buffer[2] == 0xBF)
            _offset = 3;
    }

    public Utf8JsonReader CreateReader() =>
        new(_buffer.AsSpan(_offset, _length - _offset), _eof, _state);

    public void Commit(in Utf8JsonReader reader)
    {
        _offset += (int)reader.BytesConsumed;
        _state = reader.CurrentState;
    }

    public async ValueTask<bool> RefillAsync(CancellationToken ct)
    {
        if (_eof) return false;

        var remaining = _length - _offset;
        if (remaining > 0 && _offset > 0)
            Buffer.BlockCopy(_buffer, _offset, _buffer, 0, remaining);
        _offset = 0;
        _length = remaining;

        if (_length == _buffer.Length)
        {
            var grown = new byte[_buffer.Length * 2];
            Buffer.BlockCopy(_buffer, 0, grown, 0, _length);
            _buffer = grown;
        }

        while (_length < _buffer.Length)
        {
            var read = await source.ReadAsync(_buffer.AsMemory(_length, _buffer.Length - _length), ct)
                .ConfigureAwait(false);
            if (read == 0)
            {
                _eof = true;
                break;
            }
            _length += read;
        }
        return _length > _offset;
    }

    public ValueTask DisposeAsync() => source.DisposeAsync();
}
