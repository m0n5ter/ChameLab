using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Services.Sqlite;

namespace ChameLab.Services;

public enum DictionaryKeyEdit { Add, Remove, Replace }

/// <summary>
/// The user's saved key dictionaries, persisted in SQLite through <see cref="LibraryStore"/>.
/// Provides async summary/paged queries and on-demand batched key reading alongside
/// synchronous helpers for CLI and tests.
/// </summary>
public sealed class DictionaryLibrary : IFolderLibrary
{
    private readonly LibraryStore _store;

    public DictionaryLibrary(IKeyValueStore store)
        : this(LibraryStore.For(store), ensureReadySync: true)
    {
    }

    internal DictionaryLibrary(LibraryStore store, bool ensureReadySync)
    {
        _store = store;
        KnownKeys = new KnownCardKeys(store, ensureReadySync);
        KnownKeys.Changed += () => Changed?.Invoke();
        _store.DictionariesChanged += () => Changed?.Invoke();
        _store.StateChanged += () => StateChanged?.Invoke();
        _store.DictionaryFolderRelocated += (from, to) => FolderRelocated?.Invoke(from, to);
        if (ensureReadySync && !PlatformLimits.UiThreadMustNotBlock)
            TryEnsureReadySync();
    }

    internal LibraryStore Store => _store;
    public bool IsReady => _store.IsReady;
    public KnownCardKeys KnownKeys { get; }

    private void TryEnsureReadySync()
    {
        try { _store.EnsureReadySync(); }
        catch (LibraryDatabaseException) { }
        catch (Exception) { }
    }

    private void EnsureWritable()
    {
        if (!PlatformLimits.UiThreadMustNotBlock) TryEnsureReadySync();
        if (_store.State == LibraryStoreState.Error)
            throw new InvalidOperationException(_store.ErrorMessage ?? "Dictionary library failed to load.");
    }

    public string? LoadError => _store.State == LibraryStoreState.Error ? _store.ErrorMessage : null;
    public bool IsApplyingSync => _store.IsApplyingSync;

    public event Action? Changed;
    public event Action? StateChanged;
    public event Action<string, string>? FolderRelocated;

    // ---- Async summary / paged APIs -------------------------------------

    public Task<PagedResult<DictionarySummary>> QueryPageAsync(DictionaryQuery query, int offset, int limit, CancellationToken ct = default) =>
        _store.QueryDictionariesPageAsync(query, offset, limit, ct);

    public Task<DictionarySummary?> GetSummaryAsync(string id, CancellationToken ct = default) =>
        _store.GetDictionarySummaryAsync(id, ct);

    public Task<IReadOnlyList<DictionarySummary>> GetAllSummariesAsync(int? requiredKeyLength = null, CancellationToken ct = default) =>
        _store.GetAllDictionarySummariesAsync(requiredKeyLength, ct);

    public Task<IReadOnlyList<byte[]>> GetKeysPageAsync(string id, int offset, int limit, CancellationToken ct = default) =>
        _store.GetDictionaryKeysPageAsync(id, offset, limit, ct);

    public Task<IReadOnlyList<byte[]>> GetKeysOfLengthAsync(string id, int keyLength, CancellationToken ct = default) =>
        _store.GetDictionaryKeysOfLengthAsync(id, keyLength, ct);

    public Task<IReadOnlyList<byte[]>> GetKeysFromDictionariesAsync(IReadOnlyList<string> dictionaryIds, int keyLength, CancellationToken ct = default) =>
        _store.GetKeysFromDictionariesAsync(dictionaryIds, keyLength, ct);

    public Task<int> CountUniqueKeysAsync(IReadOnlyList<string> dictionaryIds, int keyLength, IReadOnlyList<byte[]> extraKeys, CancellationToken ct = default) =>
        _store.CountUniqueKeysAsync(dictionaryIds, keyLength, extraKeys, ct);

    public Task<KeyDictionary?> GetDictionaryAsync(string id, CancellationToken ct = default) =>
        _store.GetDictionaryAsync(id, ct);

    public Task<IReadOnlyList<string>> GetFoldersAsync(CancellationToken ct = default) =>
        _store.GetFoldersAsync(1, ct);

    public Task<IReadOnlyDictionary<string, int>> GetFolderCountsAsync(CancellationToken ct = default) =>
        _store.GetFolderCountsAsync(1, ct);

    public Task<string?> FindFolderAsync(string? path, CancellationToken ct = default) =>
        _store.FindFolderAsync(1, path, ct);

    public Task<string?> AddFolderAsync(string path, CancellationToken ct = default) =>
        _store.AddFolderAsync(1, path, ct);

    public Task AddFoldersAsync(IEnumerable<string> folders, CancellationToken ct = default) =>
        _store.AddFoldersAsync(1, folders, ct);

    public Task<string?> RenameFolderAsync(string path, string newName, CancellationToken ct = default) =>
        _store.RenameFolderAsync(1, path, newName, ct);

    public Task<string?> MoveFolderAsync(string path, string parent, CancellationToken ct = default) =>
        _store.MoveFolderAsync(1, path, parent, ct);

    public Task<bool> RemoveFolderAsync(string path, CancellationToken ct = default) =>
        _store.RemoveFolderAsync(1, path, ct);

    public Task AddAsync(KeyDictionary dict, CancellationToken ct = default) =>
        _store.AddDictionariesAsync([dict], ct);

    public Task AddRangeAsync(IEnumerable<KeyDictionary> dicts, CancellationToken ct = default) =>
        _store.AddDictionariesAsync(dicts, ct);

    public Task UpdateAsync(KeyDictionary dict, CancellationToken ct = default) =>
        _store.UpdateDictionaryAsync(dict, ct);

    public Task UpdatePagedAsync(string id, string name, string color, int emptyKeyLength, int pageSize,
        IReadOnlyDictionary<int, IReadOnlyList<byte[]>> modifiedPages, int? truncatedEndCount, CancellationToken ct = default) =>
        _store.UpdateDictionaryPagedAsync(id, name, color, emptyKeyLength, pageSize, modifiedPages, truncatedEndCount, ct);

    public Task<int> AppendKeysAsync(string id, IReadOnlyList<byte[]> keys, CancellationToken ct = default) =>
        _store.AppendKeysToDictionaryAsync(id, keys, ct);

    public Task<int> EditKeysAsync(string id, IReadOnlyList<byte[]> keys, DictionaryKeyEdit edit, CancellationToken ct = default) =>
        _store.EditDictionaryKeysAsync(id, keys, edit, ct);

    public Task<bool> RenameAsync(string id, string name, CancellationToken ct = default) =>
        _store.RenameDictionaryAsync(id, name, ct);

    public Task ReorderAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        _store.ReorderDictionariesAsync(ids, ct);

    public Task<bool> RemoveAsync(string id, CancellationToken ct = default) =>
        _store.RemoveDictionaryAsync(id, ct);

    public Task<string?> MoveToFolderAsync(string id, string folder, CancellationToken ct = default) =>
        _store.MoveDictionaryToFolderAsync(id, folder, ct);

    public Task<string> FreeNameAsync(string? name, CancellationToken ct = default) =>
        _store.FreeDictionaryNameAsync(name, ct);

    public Task EnsureUniqueNamesAsync(IEnumerable<KeyDictionary> dicts, CancellationToken ct = default) =>
        _store.EnsureUniqueDictionaryNamesAsync(dicts, ct);

    public Task<IReadOnlyList<byte[]>> AllKeysAsync(KeyDictionaryType type = KeyDictionaryType.MifareClassic, CancellationToken ct = default) =>
        _store.GetAllKeysAsync(type, ct);

    // ---- Synchronous APIs (CLI, sync, tests, and compatibility) ----------

    public IReadOnlyList<KeyDictionary> Dictionaries
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null ? [] : _store.GetAllDictionariesAsync().GetAwaiter().GetResult();
        }
    }

    public IReadOnlyList<string> Folders
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null ? [] : _store.GetFoldersAsync(1).GetAwaiter().GetResult();
        }
    }

    public IEnumerable<string> ItemFolders
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null
                ? []
                : _store.GetAllDictionarySummariesAsync().GetAwaiter().GetResult().Select(d => d.Folder);
        }
    }

    public void ReplaceFromSync(IReadOnlyList<KeyDictionary> items, IEnumerable<string> folders)
    {
        if (LoadError is not null) return;
        _store.ReplaceDictionariesFromSyncAsync(items, folders).GetAwaiter().GetResult();
    }

    public void Add(KeyDictionary dict) => AddRange([dict]);

    public void AddRange(IEnumerable<KeyDictionary> dicts)
    {
        EnsureWritable();
        _store.AddDictionariesAsync(dicts).GetAwaiter().GetResult();
    }

    public void AddFolders(IEnumerable<string> folders)
    {
        EnsureWritable();
        _store.AddFoldersAsync(1, folders).GetAwaiter().GetResult();
    }

    public void Update(KeyDictionary dict)
    {
        EnsureWritable();
        _store.UpdateDictionaryAsync(dict).GetAwaiter().GetResult();
    }

    public void Reorder(IReadOnlyList<string> ids)
    {
        EnsureWritable();
        _store.ReorderDictionariesAsync(ids).GetAwaiter().GetResult();
    }

    public void Remove(KeyDictionary dict)
    {
        EnsureWritable();
        _store.RemoveDictionaryAsync(dict.Id).GetAwaiter().GetResult();
    }

    public string FreeName(string? name)
    {
        TryEnsureReadySync();
        return LoadError is not null ? (name?.Trim() ?? string.Empty) : _store.FreeDictionaryNameAsync(name).GetAwaiter().GetResult();
    }

    public void EnsureUniqueNames(IEnumerable<KeyDictionary> dicts)
    {
        TryEnsureReadySync();
        if (LoadError is null) _store.EnsureUniqueDictionaryNamesAsync(dicts).GetAwaiter().GetResult();
    }

    public string? FindFolder(string? path)
    {
        TryEnsureReadySync();
        return LoadError is not null ? null : _store.FindFolderAsync(1, path).GetAwaiter().GetResult();
    }

    public string? AddFolder(string path)
    {
        EnsureWritable();
        return _store.AddFolderAsync(1, path).GetAwaiter().GetResult();
    }

    public string? RenameFolder(string path, string newName)
    {
        EnsureWritable();
        return _store.RenameFolderAsync(1, path, newName).GetAwaiter().GetResult();
    }

    public string? MoveFolder(string path, string parent)
    {
        EnsureWritable();
        return _store.MoveFolderAsync(1, path, parent).GetAwaiter().GetResult();
    }

    public void RemoveFolder(string path)
    {
        EnsureWritable();
        _store.RemoveFolderAsync(1, path).GetAwaiter().GetResult();
    }

    public void MoveToFolder(KeyDictionary dict, string folder)
    {
        EnsureWritable();
        if (_store.MoveDictionaryToFolderAsync(dict.Id, folder).GetAwaiter().GetResult() is { } resolved)
            dict.Folder = resolved;
    }

    public IReadOnlyList<byte[]> AllKeys(KeyDictionaryType type = KeyDictionaryType.MifareClassic)
    {
        TryEnsureReadySync();
        return LoadError is not null ? [] : _store.GetAllKeysAsync(type).GetAwaiter().GetResult();
    }
}
