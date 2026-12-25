using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ChameLab.Models;
using ChameLab.Protocol;
using ChameLab.Services.Sqlite;

namespace ChameLab.Services;

/// <summary>
/// The user's saved cards, persisted in SQLite through <see cref="LibraryStore"/>.
/// Provides async summary/paged queries and on-demand payload loading alongside
/// synchronous helpers for CLI and tests.
/// </summary>
public sealed class CardLibrary : IFolderLibrary
{
    private readonly LibraryStore _store;
    private readonly ConcurrentDictionary<string, string?> _nameByIdCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string?> _colorByIdCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(TagSpecificType Tag, string UidHex, string PreferredNick), string?> _nameByIdentityCache = new();

    public CardLibrary(IKeyValueStore store)
        : this(LibraryStore.For(store), ensureReadySync: true)
    {
    }

    internal CardLibrary(LibraryStore store, bool ensureReadySync)
    {
        _store = store;
        _store.CardsChanged += () => { ClearNameCaches(); Changed?.Invoke(); };
        _store.StateChanged += () => { ClearNameCaches(); StateChanged?.Invoke(); };
        _store.CardFolderRelocated += (from, to) => FolderRelocated?.Invoke(from, to);
        if (ensureReadySync && !PlatformLimits.UiThreadMustNotBlock)
            TryEnsureReadySync();
    }

    private void ClearNameCaches()
    {
        _nameByIdCache.Clear();
        _colorByIdCache.Clear();
        _nameByIdentityCache.Clear();
    }

    internal LibraryStore Store => _store;
    public bool IsReady => _store.IsReady;

    private void TryEnsureReadySync()
    {
        try { _store.EnsureReadySync(); }
        catch (LibraryDatabaseException) { /* exposed via LoadError */ }
        catch (Exception) { /* exposed via LoadError */ }
    }

    private void EnsureWritable()
    {
        if (!PlatformLimits.UiThreadMustNotBlock) TryEnsureReadySync();
        if (_store.State == LibraryStoreState.Error)
            throw new InvalidOperationException(_store.ErrorMessage ?? "Card library failed to load.");
    }

    public string? LoadError => _store.State == LibraryStoreState.Error ? _store.ErrorMessage : null;
    public bool IsApplyingSync => _store.IsApplyingSync;

    public event Action? Changed;
    public event Action? StateChanged;
    public event Action<string, string>? FolderRelocated;

    // ---- Async summary / paged APIs (used by GUI & streaming export) ----

    public Task<PagedResult<CardSummary>> QueryPageAsync(CardQuery query, int offset, int limit, CancellationToken ct = default) =>
        _store.QueryCardsPageAsync(query, offset, limit, ct);

    public Task<CardSummary?> GetSummaryAsync(string id, CancellationToken ct = default) =>
        _store.GetCardSummaryAsync(id, ct);

    public Task<IReadOnlyList<CardSummary>> GetAllSummariesAsync(CancellationToken ct = default) =>
        _store.GetAllCardSummariesAsync(ct);

    public Task<IReadOnlyList<CardSummary>> GetSummariesBySenseAsync(TagSenseType sense, CancellationToken ct = default) =>
        _store.GetCardSummariesBySenseAsync(sense, ct);

    public Task<IReadOnlyList<CardSummary>> GetSummariesWithDataAsync(CancellationToken ct = default) =>
        _store.GetCardSummariesWithDataAsync(ct);

    public Task<IReadOnlyList<TagSpecificType>> GetTagOptionsAsync(TagSenseType? senseFilter, CancellationToken ct = default) =>
        _store.GetCardTagOptionsAsync(senseFilter, ct);

    public Task<CardSave?> GetCardAsync(string id, CancellationToken ct = default) =>
        _store.GetCardAsync(id, ct);

    public Task<IReadOnlyList<string>> GetFoldersAsync(CancellationToken ct = default) =>
        _store.GetFoldersAsync(0, ct);

    public Task<IReadOnlyDictionary<string, int>> GetFolderCountsAsync(CancellationToken ct = default) =>
        _store.GetFolderCountsAsync(0, ct);

    public Task<string?> FindFolderAsync(string? path, CancellationToken ct = default) =>
        _store.FindFolderAsync(0, path, ct);

    public Task<string?> AddFolderAsync(string path, CancellationToken ct = default) =>
        _store.AddFolderAsync(0, path, ct);

    public Task AddFoldersAsync(IEnumerable<string> folders, CancellationToken ct = default) =>
        _store.AddFoldersAsync(0, folders, ct);

    public Task<string?> RenameFolderAsync(string path, string newName, CancellationToken ct = default) =>
        _store.RenameFolderAsync(0, path, newName, ct);

    public Task<string?> MoveFolderAsync(string path, string parent, CancellationToken ct = default) =>
        _store.MoveFolderAsync(0, path, parent, ct);

    public Task<bool> RemoveFolderAsync(string path, CancellationToken ct = default) =>
        _store.RemoveFolderAsync(0, path, ct);

    public Task AddAsync(CardSave card, CancellationToken ct = default) =>
        _store.AddCardsAsync([card], ct);

    public Task AddRangeAsync(IEnumerable<CardSave> cards, CancellationToken ct = default) =>
        _store.AddCardsAsync(cards, ct);

    public Task<(int Added, int Refiled)> MergeAsync(IEnumerable<CardSave> cards, IEnumerable<string> folders, string baseFolder = "", CancellationToken ct = default) =>
        _store.MergeCardsAsync(cards, folders, baseFolder, ct);

    public Task UpdateAsync(CardSave card, CancellationToken ct = default) =>
        _store.UpdateCardAsync(card, ct);

    public Task ReorderAsync(IReadOnlyList<string> ids, CancellationToken ct = default) =>
        _store.ReorderCardsAsync(ids, ct);

    public Task<bool> RemoveAsync(string id, CancellationToken ct = default) =>
        _store.RemoveCardAsync(id, ct);

    public Task<string?> MoveToFolderAsync(string id, string folder, CancellationToken ct = default) =>
        _store.MoveCardToFolderAsync(id, folder, ct);

    public Task<string> FreeNameAsync(string? name, CancellationToken ct = default) =>
        _store.FreeCardNameAsync(name, ct);

    public Task EnsureUniqueNamesAsync(IEnumerable<CardSave> cards, CancellationToken ct = default) =>
        _store.EnsureUniqueCardNamesAsync(cards, ct);

    public Task<IReadOnlyList<CardSave>> FindMatchesAsync(CardSave card, CancellationToken ct = default) =>
        _store.FindCardMatchesAsync(card, ct);

    public Task<CardSave?> FindMatchAsync(CardSave card, string? preferredNick = null, string? preferredId = null, string? preferredName = null, CancellationToken ct = default) =>
        _store.FindCardMatchAsync(card, preferredNick, preferredId, preferredName, ct);

    public Task<CardSummary?> FindSlotFallbackMatchAsync(TagSenseType sense, TagSpecificType slotTag, string nick, CancellationToken ct = default) =>
        _store.FindSlotFallbackMatchAsync(sense, slotTag, nick, ct);

    public Task<SlotCardMatch> FindSlotMatchAsync(CardSave card, string? preferredNick = null, CancellationToken ct = default) =>
        _store.FindSlotCardMatchAsync(card, preferredNick, ct);

    /// <summary>Matches a slot card strictly by its stored GUID with no content/UID fallback.</summary>
    public async Task<SlotCardMatch> FindSlotMatchByIdAsync(Guid cardId, CardSave card, CancellationToken ct = default)
    {
        if (cardId == Guid.Empty) return new(null, SlotCardMatchKind.Unknown);
        var saved = await GetCardAsync(cardId.ToString(), ct).ConfigureAwait(false);
        if (saved is null) return new(null, SlotCardMatchKind.Unknown);
        return new(saved, SlotCardMatch.Compare(saved, card));
    }

    public Task<string?> FindNameByIdAsync(string id, CancellationToken ct = default) =>
        _store.FindCardNameByIdAsync(id, ct);

    public Task<string?> FindNameByIdentityAsync(TagSpecificType tag, byte[] uid, string? preferredNick = null, CancellationToken ct = default) =>
        _store.FindCardNameByIdentityAsync(tag, uid, preferredNick, ct);

    public Task<CardSave?> FindScanMatchAsync(CardSave scanned, CancellationToken ct = default) =>
        _store.FindScanMatchAsync(scanned, ct);

    public Task<CardSave?> FindScanMatchByMemoryAsync(CardSave scanned, Func<IReadOnlyList<byte[]>, IReadOnlyList<byte[]>, bool> sameMemory, CancellationToken ct = default) =>
        _store.FindScanMatchByMemoryAsync(scanned, sameMemory, ct);

    // ---- Synchronous APIs (for CLI, sync, tests, and compatibility) ------

    public IReadOnlyList<CardSave> Cards
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null ? [] : _store.GetAllCardsAsync().GetAwaiter().GetResult();
        }
    }

    public IReadOnlyList<string> Folders
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null ? [] : _store.GetFoldersAsync(0).GetAwaiter().GetResult();
        }
    }

    public IEnumerable<string> ItemFolders
    {
        get
        {
            TryEnsureReadySync();
            return LoadError is not null
                ? []
                : _store.GetAllCardSummariesAsync().GetAwaiter().GetResult().Select(c => c.Folder);
        }
    }

    public void ReplaceFromSync(IReadOnlyList<CardSave> items, IEnumerable<string> folders)
    {
        if (LoadError is not null) return;
        _store.ReplaceCardsFromSyncAsync(items, folders).GetAwaiter().GetResult();
    }

    public void Add(CardSave card) => AddRange([card]);

    public void AddRange(IEnumerable<CardSave> cards)
    {
        EnsureWritable();
        _store.AddCardsAsync(cards).GetAwaiter().GetResult();
    }

    public void AddFolders(IEnumerable<string> folders)
    {
        EnsureWritable();
        _store.AddFoldersAsync(0, folders).GetAwaiter().GetResult();
    }

    public (int Added, int Refiled) Merge(IEnumerable<CardSave> cards, IEnumerable<string> folders, string baseFolder = "")
    {
        EnsureWritable();
        return _store.MergeCardsAsync(cards, folders, baseFolder).GetAwaiter().GetResult();
    }

    public void Update(CardSave card)
    {
        EnsureWritable();
        _store.UpdateCardAsync(card).GetAwaiter().GetResult();
    }

    public void Reorder(IReadOnlyList<string> ids)
    {
        EnsureWritable();
        _store.ReorderCardsAsync(ids).GetAwaiter().GetResult();
    }

    public void Remove(CardSave card)
    {
        EnsureWritable();
        _store.RemoveCardAsync(card.Id).GetAwaiter().GetResult();
    }

    public string FreeName(string? name)
    {
        TryEnsureReadySync();
        return LoadError is not null ? (name?.Trim() ?? string.Empty) : _store.FreeCardNameAsync(name).GetAwaiter().GetResult();
    }

    public void EnsureUniqueNames(IEnumerable<CardSave> cards)
    {
        TryEnsureReadySync();
        if (LoadError is null) _store.EnsureUniqueCardNamesAsync(cards).GetAwaiter().GetResult();
    }

    public IReadOnlyList<CardSave> FindMatches(CardSave card)
    {
        TryEnsureReadySync();
        return LoadError is not null ? [] : _store.FindCardMatchesAsync(card).GetAwaiter().GetResult();
    }

    public CardSave? FindMatch(CardSave card, string? preferredNick = null, string? preferredId = null, string? preferredName = null)
    {
        TryEnsureReadySync();
        return LoadError is not null ? null : _store.FindCardMatchAsync(card, preferredNick, preferredId, preferredName).GetAwaiter().GetResult();
    }

    public string? FindNameById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (_nameByIdCache.TryGetValue(id, out var cached)) return cached;
        TryEnsureReadySync();
        if (LoadError is not null || !IsReady) return null;
        var found = _store.FindCardNameByIdAsync(id).GetAwaiter().GetResult();
        _nameByIdCache[id] = found;
        return found;
    }

    public string? FindColorById(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (_colorByIdCache.TryGetValue(id, out var cached)) return cached;
        TryEnsureReadySync();
        if (LoadError is not null || !IsReady) return null;
        var card = _store.GetCardAsync(id).GetAwaiter().GetResult();
        var found = card is not null ? ProfileMetadata.NormalizeColor(card.Color) : null;
        _colorByIdCache[id] = found;
        return found;
    }

    public string? FindNameByIdentity(TagSpecificType tag, byte[] uid, string? preferredNick = null)
    {
        if (uid.Length == 0) return null;
        var key = (ChameleonClient.SlotTypeFor(tag), Convert.ToHexString(uid), preferredNick ?? string.Empty);
        if (_nameByIdentityCache.TryGetValue(key, out var cached)) return cached;
        TryEnsureReadySync();
        if (LoadError is not null || !IsReady) return null;
        var found = _store.FindCardNameByIdentityAsync(tag, uid, preferredNick).GetAwaiter().GetResult();
        _nameByIdentityCache[key] = found;
        return found;
    }

    public string? FindFolder(string? path)
    {
        TryEnsureReadySync();
        return LoadError is not null ? null : _store.FindFolderAsync(0, path).GetAwaiter().GetResult();
    }

    public string? AddFolder(string path)
    {
        EnsureWritable();
        return _store.AddFolderAsync(0, path).GetAwaiter().GetResult();
    }

    public string? RenameFolder(string path, string newName)
    {
        EnsureWritable();
        return _store.RenameFolderAsync(0, path, newName).GetAwaiter().GetResult();
    }

    public string? MoveFolder(string path, string parent)
    {
        EnsureWritable();
        return _store.MoveFolderAsync(0, path, parent).GetAwaiter().GetResult();
    }

    public void RemoveFolder(string path)
    {
        EnsureWritable();
        _store.RemoveFolderAsync(0, path).GetAwaiter().GetResult();
    }

    public void MoveToFolder(CardSave card, string folder)
    {
        EnsureWritable();
        if (_store.MoveCardToFolderAsync(card.Id, folder).GetAwaiter().GetResult() is { } resolved)
            card.Folder = resolved;
    }
}
